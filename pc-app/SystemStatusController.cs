using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace PcRemote;

internal sealed record SystemStatus(
    int CpuPercent,
    int RamPercent,
    double RamUsedGb,
    double RamTotalGb,
    int BatteryPercent,
    bool BatteryCharging,
    string MediaTitle,
    string MediaApp,
    int ShutdownRemainingSec);

internal static class SystemStatusController
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public readonly ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private static readonly object CpuLock = new();
    private static ulong _prevIdle;
    private static ulong _prevTotal;
    private static bool _hasPrevCpu;

    private static readonly HashSet<string> MediaProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "YouTube Music", "Spotify", "vlc", "AppleMusic", "Music.UI", "foobar2000",
        "MusicBee", "AIMP", "PotPlayerMini64", "mpv"
    };

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "firefox", "opera", "vivaldi", "zen"
    };

    private static readonly string[] BrowserSuffixes =
    [
        " - Google Chrome",
        " - Microsoft\u200B Edge",
        " - Microsoft Edge",
        " - Brave",
        " - Mozilla Firefox",
        " - Opera",
        " - Vivaldi",
        " - Zen Browser"
    ];

    private static readonly (string Marker, string AppName)[] BrowserMediaMarkers =
    [
        (" - YouTube Music", "YouTube Music"),
        (" - YouTube", "YouTube"),
        (" - Spotify", "Spotify"),
        (" - Twitch", "Twitch"),
        (" - SoundCloud", "SoundCloud"),
        (" - Netflix", "Netflix"),
        (" - Kick", "Kick"),
        (" - Disney+", "Disney+"),
        (" - Prime Video", "Prime Video"),
    ];

    public static SystemStatus GetSnapshot()
    {
        int cpu = GetCpuPercent();
        var (ramPct, ramUsed, ramTotal) = GetMemory();
        var (batPct, charging) = GetBattery();
        var (mediaTitle, mediaApp) = GetNowPlaying();
        int shutdownSec = PowerController.GetShutdownRemainingSeconds();
        return new SystemStatus(cpu, ramPct, ramUsed, ramTotal, batPct, charging, mediaTitle, mediaApp, shutdownSec);
    }

    private static int GetCpuPercent()
    {
        lock (CpuLock)
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
                return 0;

            ulong curIdle = idle.ToUInt64();
            ulong curTotal = kernel.ToUInt64() + user.ToUInt64();

            if (!_hasPrevCpu)
            {
                _prevIdle = curIdle;
                _prevTotal = curTotal;
                _hasPrevCpu = true;
                Thread.Sleep(60);
                if (!GetSystemTimes(out idle, out kernel, out user))
                    return 0;
                curIdle = idle.ToUInt64();
                curTotal = kernel.ToUInt64() + user.ToUInt64();
            }

            ulong idleDiff = curIdle >= _prevIdle ? curIdle - _prevIdle : 0;
            ulong totalDiff = curTotal >= _prevTotal ? curTotal - _prevTotal : 0;
            _prevIdle = curIdle;
            _prevTotal = curTotal;

            if (totalDiff == 0) return 0;
            double busy = (totalDiff - idleDiff) * 100.0 / totalDiff;
            return (int)Math.Clamp(Math.Round(busy), 0, 100);
        }
    }

    private static (int pct, double usedGb, double totalGb) GetMemory()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref mem) || mem.ullTotalPhys == 0)
            return (0, 0, 0);

        double totalGb = Math.Round(mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
        double usedGb = Math.Round((mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0 * 1024.0), 1);
        return ((int)mem.dwMemoryLoad, usedGb, totalGb);
    }

    private static (int pct, bool charging) GetBattery()
    {
        if (!GetSystemPowerStatus(out var ps))
            return (-1, false);
        if (ps.BatteryLifePercent == 255)
            return (-1, false);
        return (Math.Clamp((int)ps.BatteryLifePercent, 0, 100), ps.ACLineStatus == 1);
    }

    private static (string title, string app) GetNowPlaying()
    {
        string bestTitle = "";
        string bestApp = "";
        var sb = new StringBuilder(256);

        try
        {
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                sb.Clear();
                int len = GetWindowText(hWnd, sb, sb.Capacity);
                if (len <= 0) return true;
                string title = sb.ToString().Trim();
                if (title.Length == 0) return true;

                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == 0) return true;

                string procName;
                try
                {
                    using var p = Process.GetProcessById((int)pid);
                    procName = p.ProcessName;
                }
                catch
                {
                    return true;
                }

                if (MediaProcesses.Contains(procName))
                {
                    if (string.Equals(procName, "YouTube Music", StringComparison.OrdinalIgnoreCase))
                    {
                        if (title.Equals("YouTube Music", StringComparison.OrdinalIgnoreCase))
                            return true;
                        bestTitle = title.Replace(" - YouTube Music", "", StringComparison.OrdinalIgnoreCase).Trim();
                        bestApp = "YT Music";
                        return false;
                    }
                    if (string.Equals(procName, "Spotify", StringComparison.OrdinalIgnoreCase))
                    {
                        if (title is "Spotify" or "Spotify Free" or "Spotify Premium" or "Drag")
                            return true;
                        bestTitle = title;
                        bestApp = "Spotify";
                        return false;
                    }
                    if (string.Equals(procName, "vlc", StringComparison.OrdinalIgnoreCase))
                    {
                        if (title == "VLC media player") return true;
                        bestTitle = title.Replace(" - VLC media player", "", StringComparison.OrdinalIgnoreCase).Trim();
                        bestApp = "VLC";
                        return false;
                    }
                    if (title.Length > 2 && !string.Equals(title, procName, StringComparison.OrdinalIgnoreCase))
                    {
                        bestTitle = title;
                        bestApp = procName;
                        return false;
                    }
                }
                else if (BrowserProcesses.Contains(procName) && bestTitle.Length == 0)
                {
                    string clean = title;
                    foreach (string suf in BrowserSuffixes)
                    {
                        if (clean.EndsWith(suf, StringComparison.OrdinalIgnoreCase))
                        {
                            clean = clean[..^suf.Length].Trim();
                            break;
                        }
                    }

                    foreach (var (marker, appName) in BrowserMediaMarkers)
                    {
                        int idx = clean.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
                        if (idx > 0)
                        {
                            bestTitle = clean[..idx].Trim();
                            bestApp = appName;
                            return true;
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { /* ignore */ }

        if (bestTitle.Length > 90)
            bestTitle = bestTitle[..90] + "…";
        return (bestTitle, bestApp);
    }
}
