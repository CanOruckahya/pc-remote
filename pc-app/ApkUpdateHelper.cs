using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace PcRemote;

internal sealed record ApkUpdateInfo(
    string FilePath,
    int VersionCode,
    string VersionName,
    long Size,
    string Sha256);

internal static class ApkUpdateHelper
{
    private const string ApkFileName = "PcRemote.apk";
    private static readonly object CacheLock = new();
    private static (string Path, DateTime WriteUtc, long Length, ApkUpdateInfo Info)? _cache;

    private static string[] GetCandidateDirectories()
    {
        var dirs = new List<string>();
        string? exeDir = Path.GetDirectoryName(Environment.ProcessPath);
        if (!string.IsNullOrEmpty(exeDir)) dirs.Add(exeDir);
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrEmpty(desktop)) dirs.Add(desktop);
        if (!string.IsNullOrEmpty(AppContext.BaseDirectory)) dirs.Add(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return dirs
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static ApkUpdateInfo? FindLatestApk()
    {
        ApkUpdateInfo? best = null;
        DateTime bestTime = DateTime.MinValue;

        foreach (string dir in GetCandidateDirectories())
        {
            string candidate = Path.Combine(dir, ApkFileName);
            if (!File.Exists(candidate)) continue;

            try
            {
                var fi = new FileInfo(candidate);
                if (fi.Length == 0) continue;

                var info = ReadInfoCached(fi);
                if (info == null) continue;

                if (best == null
                    || info.VersionCode > best.VersionCode
                    || (info.VersionCode == best.VersionCode && fi.LastWriteTimeUtc > bestTime))
                {
                    best = info;
                    bestTime = fi.LastWriteTimeUtc;
                }
            }
            catch { /* skip inaccessible candidate */ }
        }

        return best;
    }

    private static ApkUpdateInfo? ReadInfoCached(FileInfo fi)
    {
        lock (CacheLock)
        {
            if (_cache is { } c
                && string.Equals(c.Path, fi.FullName, StringComparison.OrdinalIgnoreCase)
                && c.WriteUtc == fi.LastWriteTimeUtc
                && c.Length == fi.Length)
            {
                return c.Info;
            }
        }

        try
        {
            using var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long size = fs.Length;
            string sha256 = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            fs.Position = 0;

            int versionCode = 0;
            string versionName = "";
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: true))
            {
                var entry = zip.GetEntry("assets/app_version.json");
                if (entry != null)
                {
                    using var es = entry.Open();
                    using var doc = JsonDocument.Parse(es);
                    var root = doc.RootElement;
                    if (root.TryGetProperty("versionCode", out var vcP) && vcP.TryGetInt32(out int vc))
                        versionCode = vc;
                    if (root.TryGetProperty("versionName", out var vnP))
                        versionName = vnP.GetString() ?? "";
                }
            }

            var info = new ApkUpdateInfo(fi.FullName, versionCode, versionName, size, sha256);
            lock (CacheLock)
            {
                _cache = (fi.FullName, fi.LastWriteTimeUtc, size, info);
            }
            return info;
        }
        catch
        {
            return null;
        }
    }

    public static IDisposable WatchApkChanges(Action<ApkUpdateInfo> onChanged)
    {
        var watchers = new List<FileSystemWatcher>();
        var debounceLock = new object();
        System.Threading.Timer? debounce = null;
        string lastKey = "";

        void ScheduleCheck()
        {
            lock (debounceLock)
            {
                debounce?.Dispose();
                debounce = new System.Threading.Timer(_ =>
                {
                    var info = FindLatestApk();
                    if (info == null) return;
                    string key = $"{info.VersionCode}:{info.Sha256}";
                    lock (debounceLock)
                    {
                        if (key == lastKey) return;
                        lastKey = key;
                    }
                    onChanged(info);
                }, null, 600, Timeout.Infinite);
            }
        }

        // Seed lastKey so initial files don't immediately double-fire on startup.
        var initial = FindLatestApk();
        if (initial != null)
            lastKey = $"{initial.VersionCode}:{initial.Sha256}";

        foreach (string dir in GetCandidateDirectories())
        {
            try
            {
                if (!Directory.Exists(dir)) continue;
                var w = new FileSystemWatcher(dir, ApkFileName)
                {
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    EnableRaisingEvents = true
                };
                w.Created += (_, _) => ScheduleCheck();
                w.Changed += (_, _) => ScheduleCheck();
                w.Renamed += (_, _) => ScheduleCheck();
                watchers.Add(w);
            }
            catch { /* ignore unwatched dir */ }
        }

        return new MultiDisposable(watchers, () =>
        {
            lock (debounceLock)
            {
                debounce?.Dispose();
                debounce = null;
            }
        });
    }

    private sealed class MultiDisposable(List<FileSystemWatcher> watchers, Action disposeTimer) : IDisposable
    {
        public void Dispose()
        {
            disposeTimer();
            foreach (var w in watchers)
            {
                try { w.Dispose(); } catch { /* ignore */ }
            }
        }
    }
}
