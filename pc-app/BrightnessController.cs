using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PcRemote;

internal sealed record BrightnessState(bool Supported, int Level);

internal static class BrightnessController
{
    private const uint MONITOR_DEFAULTTOPRIMARY = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(long pt, uint dwFlags);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

    private static readonly object Gate = new();
    private static readonly AutoResetEvent Signal = new(false);
    private static int _pendingTarget = -1;
    private static Action<BrightnessState>? _pendingCallback;
    private static int? _lastKnownLevel;
    private static bool _workerStarted;

    private static void EnsureWorker()
    {
        lock (Gate)
        {
            if (_workerStarted) return;
            _workerStarted = true;
            var t = new Thread(WorkerLoop)
            {
                IsBackground = true,
                Name = "BrightnessWorker"
            };
            t.Start();
        }
    }

    private static bool TryGetDdcBrightness(out int percent)
    {
        percent = 50;
        IntPtr hMon = MonitorFromPoint(0, MONITOR_DEFAULTTOPRIMARY);
        if (hMon == IntPtr.Zero) return false;
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0)
            return false;

        var arr = new PHYSICAL_MONITOR[count];
        if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
            return false;

        try
        {
            foreach (var m in arr)
            {
                if (GetMonitorBrightness(m.hPhysicalMonitor, out uint min, out uint cur, out uint max) && max > min)
                {
                    percent = Math.Clamp((int)Math.Round((cur - min) * 100.0 / (max - min)), 0, 100);
                    return true;
                }
            }
            return false;
        }
        finally
        {
            DestroyPhysicalMonitors(count, arr);
        }
    }

    private static bool TrySetDdcBrightness(int percent)
    {
        IntPtr hMon = MonitorFromPoint(0, MONITOR_DEFAULTTOPRIMARY);
        if (hMon == IntPtr.Zero) return false;
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0)
            return false;

        var arr = new PHYSICAL_MONITOR[count];
        if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
            return false;

        try
        {
            bool anyOk = false;
            foreach (var m in arr)
            {
                uint min = 0, max = 100;
                if (GetMonitorBrightness(m.hPhysicalMonitor, out uint gMin, out _, out uint gMax) && gMax > gMin)
                {
                    min = gMin;
                    max = gMax;
                }
                uint raw = min + (uint)Math.Round((max - min) * (percent / 100.0));
                if (SetMonitorBrightness(m.hPhysicalMonitor, raw))
                    anyOk = true;
            }
            return anyOk;
        }
        finally
        {
            DestroyPhysicalMonitors(count, arr);
        }
    }

    private static string? RunPowerShell(string script)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -Command \"{script}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return null;
            string output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit(3000);
            return p.ExitCode == 0 ? output : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetWmiBrightness(out int percent)
    {
        percent = 50;
        string? outStr = RunPowerShell("(Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightness -ErrorAction Stop | Select-Object -First 1).CurrentBrightness");
        if (int.TryParse(outStr, out int val))
        {
            percent = Math.Clamp(val, 0, 100);
            return true;
        }
        return false;
    }

    private static bool TrySetWmiBrightness(int percent)
    {
        string? outStr = RunPowerShell($"$m = Get-CimInstance -Namespace root/WMI -ClassName WmiMonitorBrightnessMethods -ErrorAction Stop | Select-Object -First 1; Invoke-CimMethod -InputObject $m -MethodName WmiSetBrightness -Arguments @{{Timeout=1; Brightness={percent}}} | Out-Null; 'OK'");
        return outStr == "OK";
    }

    public static BrightnessState GetState()
    {
        try
        {
            if (TryGetDdcBrightness(out int ddc))
            {
                _lastKnownLevel = ddc;
                return new BrightnessState(true, ddc);
            }
            if (TryGetWmiBrightness(out int wmi))
            {
                _lastKnownLevel = wmi;
                return new BrightnessState(true, wmi);
            }
        }
        catch { /* ignore */ }
        return new BrightnessState(false, _lastKnownLevel ?? 50);
    }

    public static void SetBrightness(int percent, Action<BrightnessState>? onApplied = null)
    {
        EnsureWorker();
        int clamped = Math.Clamp(percent, 0, 100);
        lock (Gate)
        {
            _pendingTarget = clamped;
            _pendingCallback = onApplied;
        }
        Signal.Set();
    }

    public static void StepBrightness(int delta, Action<BrightnessState>? onApplied = null)
    {
        int current = _lastKnownLevel ?? GetState().Level;
        SetBrightness(Math.Clamp(current + delta, 0, 100), onApplied);
    }

    private static void WorkerLoop()
    {
        while (true)
        {
            Signal.WaitOne();
            while (true)
            {
                int target;
                Action<BrightnessState>? cb;
                lock (Gate)
                {
                    target = _pendingTarget;
                    cb = _pendingCallback;
                    _pendingTarget = -1;
                    _pendingCallback = null;
                }
                if (target < 0) break;

                bool ok = TrySetDdcBrightness(target) || TrySetWmiBrightness(target);
                if (ok)
                    _lastKnownLevel = target;

                cb?.Invoke(new BrightnessState(ok || _lastKnownLevel.HasValue, _lastKnownLevel ?? target));
            }
        }
    }
}
