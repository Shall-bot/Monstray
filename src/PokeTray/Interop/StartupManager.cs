using System;
using System.IO;
using Microsoft.Win32;

namespace PokeTray.Interop;

/// <summary>
/// Manages automatic startup when Windows boots/logs in via HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
/// </summary>
public static class StartupManager
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "PokeTray";
    /// <summary>
    /// The exe that Windows should start at login: the one that is running now, unless this is a
    /// development build (bin\Debug or bin\Release), in which case an already registered exe
    /// (normally the published one) is kept so test runs never hijack auto-start.
    /// </summary>
    public static string GetPreferredExecutablePath()
    {
        string current = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "PokeTray.exe");
        bool isDevBuild = current.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase) ||
                          current.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase);
        if (isDevBuild)
        {
            string? registered = GetRegisteredExecutablePath();
            if (!string.IsNullOrEmpty(registered) && File.Exists(registered))
            {
                return registered;
            }
        }
        return current;
    }

    private static string? GetRegisteredExecutablePath()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            return (key?.GetValue(ValueName) as string)?.Trim('"');
        }
        catch
        {
            return null;
        }
    }

    public static bool IsAutoStartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
            string? val = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static void SetAutoStart(bool enable)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);
            if (key == null) return;

            if (enable)
            {
                string exePath = GetPreferredExecutablePath();
                key.SetValue(ValueName, $"\"{exePath}\"", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
        catch
        {
            // Ignore registry permission errors if any
        }
    }
}
