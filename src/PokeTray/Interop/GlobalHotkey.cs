using System;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace PokeTray.Interop;

/// <summary>
/// A system-wide keyboard shortcut (RegisterHotKey) delivered to a hidden message-only window.
/// While PokéTray runs, Windows routes the combination to us instead of the focused app.
/// </summary>
public sealed class GlobalHotkey : IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_SHIFT = 0x0004, MOD_WIN = 0x0008, MOD_NOREPEAT = 0x4000;
    private const int HotkeyId = 0x5054; // "PT"

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private readonly HwndSource _source;
    private readonly Action _onPressed;
    private bool _disposed;

    /// <summary>False when another app already owns the combination.</summary>
    public bool IsRegistered { get; }
    public string Display { get; }

    private GlobalHotkey(uint modifiers, uint vk, string display, Action onPressed)
    {
        _onPressed = onPressed;
        Display = display;
        // HWND_MESSAGE (-3): a message-only window, never shown, not in Alt+Tab
        _source = new HwndSource(new HwndSourceParameters("PokeTrayHotkey") { ParentWindow = new IntPtr(-3), WindowStyle = 0 });
        _source.AddHook(WndProc);
        IsRegistered = RegisterHotKey(_source.Handle, HotkeyId, modifiers | MOD_NOREPEAT, vk);
    }

    /// <summary>Registers <paramref name="text"/> (e.g. "Alt+Q"). Returns null if the text is not a valid shortcut.</summary>
    public static GlobalHotkey? TryCreate(string text, Action onPressed)
    {
        return TryParse(text, out uint mods, out uint vk, out string display)
            ? new GlobalHotkey(mods, vk, display, onPressed)
            : null;
    }

    /// <summary>
    /// Parses "Alt+Q", "Ctrl+Shift+Space", "Win+F9"… At least one modifier is required, so a plain key
    /// can never be taken away from every other app by accident.
    /// </summary>
    public static bool TryParse(string? text, out uint modifiers, out uint vk, out string display)
    {
        modifiers = 0;
        vk = 0;
        display = "";
        if (string.IsNullOrWhiteSpace(text)) return false;

        Key key = Key.None;
        foreach (string raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "alt": modifiers |= MOD_ALT; break;
                case "ctrl":
                case "control": modifiers |= MOD_CONTROL; break;
                case "shift": modifiers |= MOD_SHIFT; break;
                case "win":
                case "windows": modifiers |= MOD_WIN; break;
                default:
                    if (key != Key.None) return false; // two non-modifier keys
                    string name = raw.Length == 1 && char.IsDigit(raw[0]) ? "D" + raw : raw;
                    if (!Enum.TryParse(name, ignoreCase: true, out key) || key == Key.None) return false;
                    break;
            }
        }

        if (modifiers == 0 || key == Key.None) return false;
        vk = (uint)KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return false;

        uint mods = modifiers;
        string Part(uint flag, string label) => (mods & flag) != 0 ? label + "+" : "";
        string keyName = key.ToString();
        if (keyName.Length == 2 && keyName[0] == 'D' && char.IsDigit(keyName[1])) keyName = keyName[1..];
        display = Part(MOD_CONTROL, "Ctrl") + Part(MOD_ALT, "Alt") + Part(MOD_SHIFT, "Shift") + Part(MOD_WIN, "Win") + keyName;
        return true;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            _onPressed();
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (IsRegistered) UnregisterHotKey(_source.Handle, HotkeyId);
        _source.RemoveHook(WndProc);
        _source.Dispose();
    }
}
