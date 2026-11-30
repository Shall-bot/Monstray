using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Monstray.Interop;

/// <summary>
/// The app used to be called "PokéTray". On the first start under the new name everything the old version kept is
/// carried over, so nothing is lost: %LOCALAPPDATA%\PokeTray (tray files, notes, settings, preview cache) moves to
/// %LOCALAPPDATA%\Monstray with the paths inside tray.json updated, and the old "Start with Windows" entry is replaced.
/// Runs once; afterwards the old folder and registry value no longer exist.
/// </summary>
internal static class LegacyMigration
{
    private const string OldName = "PokeTray";

    /// <summary>Moves the old data folder over. Returns true when the old version was set to start with Windows.</summary>
    public static bool Run(string newDir)
    {
        bool hadAutoStart = false;
        try
        {
            using var runKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (runKey?.GetValue(OldName) != null)
            {
                hadAutoStart = true;
                runKey.DeleteValue(OldName, throwOnMissingValue: false);
            }
        }
        catch { }

        string oldDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), OldName);
        MoveData(oldDir, newDir);
        return hadAutoStart;
    }

    /// <summary>Moves (or merges) the old data folder into the new one and fixes the paths in tray.json.</summary>
    internal static void MoveData(string oldDir, string newDir)
    {
        if (!Directory.Exists(oldDir) || string.Equals(Path.GetFullPath(oldDir), Path.GetFullPath(newDir), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            if (!Directory.Exists(newDir))
            {
                Directory.Move(oldDir, newDir);
            }
            else
            {
                // A test run may already have created the new folder: merge, never overwrite
                foreach (var entry in Directory.EnumerateFileSystemEntries(oldDir))
                {
                    string target = Path.Combine(newDir, Path.GetFileName(entry));
                    if (File.Exists(target) || Directory.Exists(target)) continue;
                    if (Directory.Exists(entry)) Directory.Move(entry, target); else File.Move(entry, target);
                }
                try { Directory.Delete(oldDir, recursive: false); } catch { }   // only when nothing was left behind
            }

            // The tray manifest stores full paths of the files it keeps (session copies, exported notes)
            string manifest = Path.Combine(newDir, "tray.json");
            if (File.Exists(manifest))
            {
                string json = File.ReadAllText(manifest);
                string oldJson = oldDir.Replace(@"\", @"\\");
                string newJson = newDir.Replace(@"\", @"\\");
                string updated = Regex.Replace(json, Regex.Escape(oldJson), newJson.Replace("$", "$$"), RegexOptions.IgnoreCase);
                if (updated != json) File.WriteAllText(manifest, updated);
            }
        }
        catch { }
    }
}
