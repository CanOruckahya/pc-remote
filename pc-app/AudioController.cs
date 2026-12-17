using System.Runtime.InteropServices;

namespace PcRemote;

internal sealed record AudioDeviceInfo(string Id, string Name, bool Active);
internal sealed record AudioState(int Volume, bool Muted, List<AudioDeviceInfo> Devices);

internal static class AudioController
{
    private static readonly Guid ClsidDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidDeviceEnumerator = new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid IidEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid ClsidPolicyConfig = new("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
    private static readonly Guid IidPolicyConfig = new("F8679F50-850A-41CF-9C72-430F290290C8");
    private static readonly Guid FmtIdFriendlyName = new("A45C254E-DF1C-4EFD-8020-67D146A850E0");

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptrVal;
        [FieldOffset(16)] public long pad;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnEnumEndpoints(IntPtr self, int dataFlow, uint stateMask, out IntPtr ppDevices);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetDefaultEndpoint(IntPtr self, int dataFlow, int role, out IntPtr ppEndpoint);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetCount(IntPtr self, out uint count);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnItem(IntPtr self, uint index, out IntPtr ppDevice);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnActivate(IntPtr self, ref Guid iid, uint clsCtx, IntPtr activationParams, out IntPtr ppIf);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnOpenPropStore(IntPtr self, uint stgmAccess, out IntPtr ppProps);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetId(IntPtr self, out IntPtr ppstrId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetValue(IntPtr self, ref PropertyKey key, out PropVariant pv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnSetScalar(IntPtr self, float level, ref Guid eventCtx);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetScalar(IntPtr self, out float level);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnSetMute(IntPtr self, [MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventCtx);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnGetMute(IntPtr self, [MarshalAs(UnmanagedType.Bool)] out bool mute);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int FnSetDefaultEndpoint(
        IntPtr self, [MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);

    private static T Slot<T>(IntPtr comPtr, int index) where T : Delegate
    {
        IntPtr vtbl = Marshal.ReadIntPtr(comPtr);
        IntPtr fnPtr = Marshal.ReadIntPtr(vtbl, index * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    private static void SafeRelease(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero) Marshal.Release(ptr);
    }

    private static IntPtr CreateEnumerator()
    {
        Guid clsid = ClsidDeviceEnumerator;
        Guid iid = IidDeviceEnumerator;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out IntPtr enumerator);
        return hr >= 0 ? enumerator : IntPtr.Zero;
    }

    private static string? ReadDeviceId(IntPtr device)
    {
        if (Slot<FnGetId>(device, 5)(device, out IntPtr strPtr) < 0 || strPtr == IntPtr.Zero)
            return null;
        try { return Marshal.PtrToStringUni(strPtr); }
        finally { Marshal.FreeCoTaskMem(strPtr); }
    }

    private static string ReadFriendlyName(IntPtr device, string fallback)
    {
        IntPtr store = IntPtr.Zero;
        try
        {
            if (Slot<FnOpenPropStore>(device, 4)(device, 0, out store) < 0 || store == IntPtr.Zero)
                return fallback;

            var key = new PropertyKey { fmtid = FmtIdFriendlyName, pid = 14 };
            var pv = new PropVariant();
            if (Slot<FnGetValue>(store, 5)(store, ref key, out pv) < 0)
                return fallback;

            try
            {
                if (pv.vt == 31 && pv.ptrVal != IntPtr.Zero)
                    return Marshal.PtrToStringUni(pv.ptrVal) ?? fallback;
                return fallback;
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }
        finally
        {
            SafeRelease(store);
        }
    }

    private static IntPtr ActivateDefaultVolume(out IntPtr enumerator, out IntPtr device)
    {
        enumerator = CreateEnumerator();
        device = IntPtr.Zero;
        if (enumerator == IntPtr.Zero) return IntPtr.Zero;

        if (Slot<FnGetDefaultEndpoint>(enumerator, 4)(enumerator, 0, 1, out device) < 0 || device == IntPtr.Zero)
            return IntPtr.Zero;

        Guid iid = IidEndpointVolume;
        if (Slot<FnActivate>(device, 3)(device, ref iid, 23, IntPtr.Zero, out IntPtr vol) < 0)
            return IntPtr.Zero;

        return vol;
    }

    public static AudioState GetAudioState()
    {
        var devices = new List<AudioDeviceInfo>();
        int volume = 50;
        bool muted = false;

        IntPtr enumerator = IntPtr.Zero;
        IntPtr defDevice = IntPtr.Zero;
        IntPtr epVol = IntPtr.Zero;
        IntPtr collection = IntPtr.Zero;

        try
        {
            enumerator = CreateEnumerator();
            if (enumerator == IntPtr.Zero)
                return new AudioState(volume, muted, devices);

            string? defaultId = null;
            if (Slot<FnGetDefaultEndpoint>(enumerator, 4)(enumerator, 0, 1, out defDevice) >= 0 && defDevice != IntPtr.Zero)
            {
                defaultId = ReadDeviceId(defDevice);
                Guid iid = IidEndpointVolume;
                if (Slot<FnActivate>(defDevice, 3)(defDevice, ref iid, 23, IntPtr.Zero, out epVol) >= 0 && epVol != IntPtr.Zero)
                {
                    if (Slot<FnGetScalar>(epVol, 9)(epVol, out float scalar) >= 0)
                        volume = Math.Clamp((int)Math.Round(scalar * 100f), 0, 100);
                    Slot<FnGetMute>(epVol, 15)(epVol, out muted);
                }
            }

            if (Slot<FnEnumEndpoints>(enumerator, 3)(enumerator, 0, 1, out collection) >= 0 && collection != IntPtr.Zero)
            {
                if (Slot<FnGetCount>(collection, 3)(collection, out uint count) >= 0)
                {
                    var getItem = Slot<FnItem>(collection, 4);
                    for (uint i = 0; i < count; i++)
                    {
                        if (getItem(collection, i, out IntPtr dev) < 0 || dev == IntPtr.Zero) continue;
                        try
                        {
                            string? id = ReadDeviceId(dev);
                            if (string.IsNullOrEmpty(id)) continue;
                            string name = ReadFriendlyName(dev, $"Ses Cihazi {i + 1}");
                            devices.Add(new AudioDeviceInfo(id, name, id == defaultId));
                        }
                        finally
                        {
                            SafeRelease(dev);
                        }
                    }
                }
            }
        }
        catch { /* ignore COM failures */ }
        finally
        {
            SafeRelease(collection);
            SafeRelease(epVol);
            SafeRelease(defDevice);
            SafeRelease(enumerator);
        }

        return new AudioState(volume, muted, devices);
    }

    public static void SetVolume(int percent)
    {
        IntPtr enumerator = IntPtr.Zero;
        IntPtr device = IntPtr.Zero;
        IntPtr epVol = IntPtr.Zero;
        try
        {
            epVol = ActivateDefaultVolume(out enumerator, out device);
            if (epVol == IntPtr.Zero) return;

            int clamped = Math.Clamp(percent, 0, 100);
            Guid ctx = Guid.Empty;
            Slot<FnSetScalar>(epVol, 7)(epVol, clamped / 100f, ref ctx);

            if (clamped > 0 && Slot<FnGetMute>(epVol, 15)(epVol, out bool isMuted) >= 0 && isMuted)
                Slot<FnSetMute>(epVol, 14)(epVol, false, ref ctx);
        }
        catch { /* ignore */ }
        finally
        {
            SafeRelease(epVol);
            SafeRelease(device);
            SafeRelease(enumerator);
        }
    }

    public static void ToggleMute()
    {
        IntPtr enumerator = IntPtr.Zero;
        IntPtr device = IntPtr.Zero;
        IntPtr epVol = IntPtr.Zero;
        try
        {
            epVol = ActivateDefaultVolume(out enumerator, out device);
            if (epVol == IntPtr.Zero) return;

            if (Slot<FnGetMute>(epVol, 15)(epVol, out bool isMuted) >= 0)
            {
                Guid ctx = Guid.Empty;
                Slot<FnSetMute>(epVol, 14)(epVol, !isMuted, ref ctx);
            }
        }
        catch { /* ignore */ }
        finally
        {
            SafeRelease(epVol);
            SafeRelease(device);
            SafeRelease(enumerator);
        }
    }

    public static bool SetDefaultOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        IntPtr policy = IntPtr.Zero;
        try
        {
            Guid clsid = ClsidPolicyConfig;
            Guid iid = IidPolicyConfig;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out policy) < 0 || policy == IntPtr.Zero)
                return false;

            var setDefault = Slot<FnSetDefaultEndpoint>(policy, 13);
            setDefault(policy, deviceId, 0);
            setDefault(policy, deviceId, 1);
            setDefault(policy, deviceId, 2);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            SafeRelease(policy);
        }
    }
}
