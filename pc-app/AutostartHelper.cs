using System.Diagnostics;
using Microsoft.Win32;

namespace PcRemote;

internal static class AutostartHelper
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string TaskName = "PcRemote";

    private static int RunSchtasks(string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p == null) return -1;
            p.WaitForExit(3000);
            return p.ExitCode;
        }
        catch
        {
            return -1;
        }
    }

    public static bool IsEnabled()
    {
        if (RunSchtasks($"/Query /TN \"{TaskName}\"") == 0)
            return true;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
            return key?.GetValue(TaskName) != null;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
            key?.DeleteValue(TaskName, false);
        }
        catch { /* ignore */ }

        if (enabled)
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
            {
                RunSchtasks($"/Create /TN \"{TaskName}\" /TR \"\\\"{exe}\\\"\" /SC ONLOGON /RL HIGHEST /F");
            }
        }
        else
        {
            RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        }

        return IsEnabled();
    }
}
