using System;
using System.IO;
using System.Text.Json;

namespace Monstray;

/// <summary>
/// User-editable settings in %LOCALAPPDATA%\Monstray\settings.json.
/// The file is created with the defaults on first run so it is easy to find and edit.
/// </summary>
public sealed class AppSettings
{
    public const string DefaultOpenTrayHotkey = "Alt+Q";

    /// <summary>Global shortcut that opens the tray under the mouse pointer, e.g. "Alt+Q", "Ctrl+Shift+Space".</summary>
    public string OpenTrayHotkey { get; set; } = DefaultOpenTrayHotkey;

    /// <summary>Play the Windows notification sound when a Pomodoro phase or a countdown ends.</summary>
    public bool TimerSound { get; set; } = true;

    /// <summary>Use the GPU for drawing (more memory: the graphics driver loads into the process). Default: off.</summary>
    public bool GpuRendering { get; set; }

    /// <summary>Reads only "gpuRendering" without creating the file (needed before any window exists).</summary>
    public static bool PeekGpuRendering()
    {
        try
        {
            if (!File.Exists(FilePath)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            return doc.RootElement.TryGetProperty("gpuRendering", out var v) && v.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Monstray", "settings.json");

    // Relaxed escaping keeps the file human-editable ("Alt+Q", not "Alt+Q").
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json);
                if (loaded != null)
                {
                    if (string.IsNullOrWhiteSpace(loaded.OpenTrayHotkey)) loaded.OpenTrayHotkey = DefaultOpenTrayHotkey;
                    return loaded;
                }
            }
        }
        catch
        {
            // Unreadable file: fall back to defaults (and leave the file alone so the user can fix it)
            return new AppSettings();
        }

        var defaults = new AppSettings();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(defaults, Json));
        }
        catch { }
        return defaults;
    }
}
