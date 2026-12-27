using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PcRemote;

internal static class PowerController
{
    private const uint WM_SYSCOMMAND = 0x0112;
    private const int SC_MONITORPOWER = 0xF170;
    private const int MONITOR_OFF = 2;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private static readonly IntPtr HWND_BROADCAST = new(0xFFFF);

    private static readonly object TimerLock = new();
    private static DateTime? _shutdownTargetUtc;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint fuFlags, uint uTimeout, out IntPtr lpdwResult);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    public static int GetShutdownRemainingSeconds()
    {
        lock (TimerLock)
        {
            if (_shutdownTargetUtc is not DateTime target) return 0;
            double secs = (target - DateTime.UtcNow).TotalSeconds;
            if (secs <= 0)
            {
                _shutdownTargetUtc = null;
                return 0;
            }
            return (int)Math.Ceiling(secs);
        }
    }

    public static (bool ok, string message) Execute(string action, int delayMinutes = 0, bool dryRun = false)
    {
        string act = (action ?? "").Trim().ToLowerInvariant();
        if (act is not ("lock" or "screen_off" or "sleep" or "shutdown" or "restart" or "cancel_shutdown"))
            return (false, "unknown_action");

        int clampedMins = Math.Clamp(delayMinutes, 0, 720);

        if (dryRun)
        {
            lock (TimerLock)
            {
                if (act == "shutdown")
                    _shutdownTargetUtc = clampedMins > 0 ? DateTime.UtcNow.AddMinutes(clampedMins) : null;
                else if (act == "cancel_shutdown")
                    _shutdownTargetUtc = null;
            }
            return (true, $"dry_run:{act}");
        }

        try
        {
            switch (act)
            {
                case "lock":
                    return (LockWorkStation(), "locked");

                case "screen_off":
                    SendMessageTimeout(HWND_BROADCAST, WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER), new IntPtr(MONITOR_OFF), SMTO_ABORTIFHUNG, 1000, out _);
                    return (true, "screen_off");

                case "sleep":
                    _ = SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false);
                    return (true, "sleep");

                case "shutdown":
                    int seconds = clampedMins * 60;
                    Process.Start(new ProcessStartInfo("shutdown.exe", $"/s /t {seconds}")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    lock (TimerLock)
                    {
                        _shutdownTargetUtc = clampedMins > 0 ? DateTime.UtcNow.AddMinutes(clampedMins) : null;
                    }
                    return (true, clampedMins > 0 ? $"shutdown_in_{clampedMins}m" : "shutdown_now");

                case "restart":
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    return (true, "restart");

                case "cancel_shutdown":
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/a")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                    lock (TimerLock)
                    {
                        _shutdownTargetUtc = null;
                    }
                    return (true, "shutdown_cancelled");
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }

        return (false, "unknown_action");
    }
}
