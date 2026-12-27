using System.Diagnostics;

namespace PcRemote;

internal static class AppLauncher
{
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["steam"] = "Steam",
        ["discord"] = "Discord",
        ["ytmusic"] = "YouTube Music",
        ["spotify"] = "Spotify",
        ["browser"] = "Tarayıcı",
        ["youtube"] = "YouTube",
        ["netflix"] = "Netflix",
        ["explorer"] = "Dosyalar",
        ["taskmgr"] = "Görev Yöneticisi",
        ["ghelper"] = "G-Helper",
        ["show_desktop"] = "Masaüstü",
        ["screenshot"] = "Ekran Alıntısı",
        ["move_monitor"] = "Monitör Değiştir",
        ["alt_f4"] = "Pencereyi Kapat",
    };

    public static (bool ok, string label) Launch(string? id, bool dryRun = false)
    {
        if (string.IsNullOrWhiteSpace(id)) return (false, "");
        string key = id.Trim().ToLowerInvariant();
        if (!Labels.TryGetValue(key, out string? label))
            return (false, "");

        if (dryRun) return (true, label);

        try
        {
            switch (key)
            {
                case "steam":
                    StartIfExistsOrUri(
                        [@"C:\Program Files (x86)\Steam\steam.exe", @"C:\Program Files\Steam\steam.exe"],
                        "steam://open/main");
                    return (true, label);

                case "discord":
                    string discordUpdate = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Discord", "Update.exe");
                    if (File.Exists(discordUpdate))
                    {
                        Process.Start(new ProcessStartInfo(discordUpdate, "--processStart Discord.exe")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                    }
                    else
                    {
                        OpenShellTarget("discord://");
                    }
                    return (true, label);

                case "ytmusic":
                    LaunchYouTubeMusic();
                    return (true, label);

                case "netflix":
                    OpenShellTarget("https://www.netflix.com");
                    return (true, label);

                case "spotify":
                    StartIfExistsOrUri(
                        [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Spotify", "Spotify.exe")],
                        "spotify:");
                    return (true, label);

                case "browser":
                    OpenShellTarget("https://www.google.com");
                    return (true, label);

                case "youtube":
                    OpenShellTarget("https://www.youtube.com");
                    return (true, label);

                case "explorer":
                    OpenShellTarget("explorer.exe");
                    return (true, label);

                case "taskmgr":
                    OpenShellTarget("taskmgr.exe");
                    return (true, label);

                case "ghelper":
                    return (LaunchGHelper(), label);

                case "show_desktop":
                    WinInput.SendKey("d", ["win"]);
                    return (true, label);

                case "screenshot":
                    WinInput.SendKey("s", ["win", "shift"]);
                    return (true, label);

                case "move_monitor":
                    WinInput.SendKey("right", ["win", "shift"]);
                    return (true, label);

                case "alt_f4":
                    WinInput.SendKey("f4", ["alt"]);
                    return (true, label);
            }
        }
        catch
        {
            return (false, label);
        }

        return (false, "");
    }

    private static void LaunchYouTubeMusic()
    {
        var procs = Process.GetProcessesByName("YouTube Music");
        bool wasRunning = procs.Length > 0;
        bool alreadyHasTrack = false;
        foreach (var p in procs)
        {
            using (p)
            {
                try
                {
                    string wt = p.MainWindowTitle?.Trim() ?? "";
                    if (wt.Length > 0 && !wt.Equals("YouTube Music", StringComparison.OrdinalIgnoreCase))
                        alreadyHasTrack = true;
                }
                catch { /* ignore */ }
            }
        }

        string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string[] candidates =
        [
            Path.Combine(localApp, "Programs", "youtube-music", "YouTube Music.exe"),
            Path.Combine(localApp, "youtube-music", "YouTube Music.exe"),
            Path.Combine(appData, "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar", "YouTube Music.lnk")
        ];

        bool launchedDesktop = false;
        foreach (string c in candidates)
        {
            if (!File.Exists(c)) continue;
            try
            {
                OpenShellTarget(c);
                launchedDesktop = true;
                break;
            }
            catch { /* try next candidate / browser fallback */ }
        }

        bool usedBrowserFallback = false;
        if (!launchedDesktop)
        {
            OpenShellTarget("https://music.youtube.com");
            usedBrowserFallback = true;
        }

        if (!wasRunning || usedBrowserFallback)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(3200);
                WinInput.SendKey("media_play_pause");
            });
        }
        else if (!alreadyHasTrack)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(500);
                WinInput.SendKey("media_play_pause");
            });
        }
    }

    private static bool LaunchGHelper()
    {
        try
        {
            foreach (var p in Process.GetProcessesByName("GHelper"))
            {
                using (p)
                {
                    string? path = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        OpenShellTarget(path);
                        return true;
                    }
                }
            }
        }
        catch { /* ignore access restrictions */ }

        string[] candidates =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GHelper", "GHelper.exe"),
            @"C:\Program Files\GHelper\GHelper.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "GHelper.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "GHelper.exe"),
        ];

        foreach (string c in candidates)
        {
            if (File.Exists(c))
            {
                OpenShellTarget(c);
                return true;
            }
        }
        return false;
    }

    private static void StartIfExistsOrUri(string[] exePaths, string fallbackUri)
    {
        foreach (string p in exePaths)
        {
            if (File.Exists(p))
            {
                OpenShellTarget(p);
                return;
            }
        }
        OpenShellTarget(fallbackUri);
    }

    private static void OpenShellTarget(string target)
    {
        Process.Start(new ProcessStartInfo(target)
        {
            UseShellExecute = true
        });
    }
}
