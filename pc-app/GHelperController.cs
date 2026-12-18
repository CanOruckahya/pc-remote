using System.Text.Json;

namespace PcRemote;

internal sealed record GHelperState(bool Installed, int ModeId, string ModeName);

internal static class GHelperController
{
    private static string ConfigDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "GHelper");

    private static string ConfigPath => Path.Combine(ConfigDir, "config.json");

    public static GHelperState GetState()
    {
        try
        {
            string path = ConfigPath;
            if (!File.Exists(path))
            {
                bool running = System.Diagnostics.Process.GetProcessesByName("GHelper").Length > 0;
                return running ? new GHelperState(true, 0, "G-Helper") : new GHelperState(false, -1, "");
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;

            int modeId = root.TryGetProperty("performance_mode", out var pm) && pm.TryGetInt32(out int id)
                ? id
                : 0;

            string modeName = modeId switch
            {
                0 => "Balanced",
                1 => "Turbo",
                2 => "Silent",
                _ => root.TryGetProperty($"mode_name_{modeId}", out var mn) && mn.ValueKind == JsonValueKind.String
                    ? mn.GetString() ?? $"Mod {modeId}"
                    : $"Mod {modeId}"
            };

            return new GHelperState(true, modeId, modeName);
        }
        catch
        {
            return new GHelperState(false, -1, "");
        }
    }

    public static IDisposable? WatchChanges(Action<GHelperState> onChanged)
    {
        try
        {
            if (!Directory.Exists(ConfigDir)) return null;

            var gate = new object();
            int lastModeId = GetState().ModeId;
            CancellationTokenSource? debounceCts = null;

            void TriggerRead()
            {
                CancellationToken ct;
                lock (gate)
                {
                    debounceCts?.Cancel();
                    debounceCts?.Dispose();
                    debounceCts = new CancellationTokenSource();
                    ct = debounceCts.Token;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(60, ct);
                        var state = GetState();
                        if (!state.Installed) return;
                        bool changed;
                        lock (gate)
                        {
                            changed = state.ModeId != lastModeId;
                            if (changed) lastModeId = state.ModeId;
                        }
                        if (changed) onChanged(state);
                    }
                    catch (OperationCanceledException) { }
                    catch { /* ignore */ }
                }, ct);
            }

            var watcher = new FileSystemWatcher(ConfigDir, "config.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                EnableRaisingEvents = true
            };
            watcher.Changed += (_, _) => TriggerRead();
            watcher.Created += (_, _) => TriggerRead();
            watcher.Renamed += (_, _) => TriggerRead();
            return watcher;
        }
        catch
        {
            return null;
        }
    }

    public static void CycleMode()
    {
        try
        {
            string path = ConfigPath;
            if (File.Exists(path))
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.TryGetProperty("keybind_profile", out var kp) && kp.TryGetInt32(out int val))
                {
                    ushort vk = (ushort)(val & 0xFFFF);
                    if (vk != 0)
                    {
                        var mods = new List<ushort>(3);
                        if ((val & 0x20000) != 0) mods.Add(0x11); // Ctrl
                        if ((val & 0x10000) != 0) mods.Add(0x10); // Shift
                        if ((val & 0x40000) != 0) mods.Add(0x12); // Alt
                        WinInput.SendVk(vk, mods.ToArray());
                        return;
                    }
                }
            }
        }
        catch { /* fall back to G-Helper default shortcut */ }

        WinInput.SendKey("f5", ["ctrl", "shift"]);
    }
}
