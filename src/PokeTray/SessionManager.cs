using System;
using System.IO;

namespace PokeTray;

/// <summary>
/// Manages %LOCALAPPDATA%\PokeTray\session\<timestamp>\ lifecycle.
/// Cleans up stale sessions on startup (crash recovery) and deletes current session on exit/shutdown.
/// </summary>
public sealed class SessionManager
{
    public string RootSessionDir { get; }
    public string CurrentSessionDir { get; }

    public SessionManager()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        RootSessionDir = Path.Combine(localAppData, "PokeTray", "session");
        string stamp = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Environment.ProcessId}";
        CurrentSessionDir = Path.Combine(RootSessionDir, stamp);
    }

    public void InitializeAndCleanStaleSessions()
    {
        try
        {
            if (Directory.Exists(RootSessionDir))
            {
                foreach (string subDir in Directory.GetDirectories(RootSessionDir))
                {
                    if (string.Equals(subDir, CurrentSessionDir, StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Never wipe the files of another PokéTray instance that is still running
                    // (e.g. a second launch, or `--full-test` while the app is open).
                    if (IsOwnedByLiveInstance(subDir))
                        continue;

                    TryDeleteDirectory(subDir);
                }
            }

            Directory.CreateDirectory(CurrentSessionDir);
        }
        catch
        {
            // Ignore locked directory errors from another active instance
        }
    }

    public string AllocateUniqueFilePath(string desiredFileName)
    {
        Directory.CreateDirectory(CurrentSessionDir);

        string safeName = SanitizeFileName(desiredFileName);
        string candidate = Path.Combine(CurrentSessionDir, safeName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        string stem = Path.GetFileNameWithoutExtension(safeName);
        string ext = Path.GetExtension(safeName);
        int counter = 2;
        while (true)
        {
            string next = Path.Combine(CurrentSessionDir, $"{stem}_{counter}{ext}");
            if (!File.Exists(next))
            {
                return next;
            }
            counter++;
        }
    }

    public void CleanupCurrentSession()
    {
        TryDeleteDirectory(CurrentSessionDir);
    }

    /// <summary>
    /// Session folders are named "yyyyMMdd_HHmmss_{pid}". A folder is live when a PokéTray process with
    /// that PID exists and was started no later than the folder's timestamp (guards against PID reuse).
    /// </summary>
    internal static bool IsOwnedByLiveInstance(string sessionDir)
    {
        string name = Path.GetFileName(sessionDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        int lastUnderscore = name.LastIndexOf('_');
        if (lastUnderscore <= 0 || !int.TryParse(name[(lastUnderscore + 1)..], out int pid))
            return false;
        if (pid == Environment.ProcessId)
            return false;

        if (!DateTime.TryParseExact(name[..lastUnderscore], "yyyyMMdd_HHmmss",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeLocal, out DateTime stamp))
            return false;

        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(pid);
            if (proc.HasExited) return false;
            if (!string.Equals(proc.ProcessName, "PokeTray", StringComparison.OrdinalIgnoreCase)) return false;
            // The folder is created right after start-up, so the process must have started before it.
            return proc.StartTime <= stamp.AddSeconds(5);
        }
        catch
        {
            // No such process (ArgumentException) or access denied: treat as not live.
            return false;
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup on shutdown
        }
    }

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "item.bin";

        char[] invalid = Path.GetInvalidFileNameChars();
        var chars = name.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (Array.IndexOf(invalid, chars[i]) >= 0)
            {
                chars[i] = '_';
            }
        }

        string cleaned = new string(chars).Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "item.bin" : cleaned;
    }
}
