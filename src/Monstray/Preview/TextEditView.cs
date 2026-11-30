using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using Monstray.Timers;

namespace Monstray.Preview;

/// <summary>A text file as read from disk: its text plus how to write it back the same way.</summary>
internal sealed class TextFile
{
    public required string Text { get; init; }
    public required Encoding Encoding { get; init; }
    public required bool Bom { get; init; }
    public required string EncodingName { get; init; }
    public required string Eol { get; init; }
    public required bool Truncated { get; init; }

    public const int MaxBytes = 256 * 1024;

    /// <summary>
    /// Reads up to 256 KB. UTF-8 / UTF-16 BOMs are honoured; without one the bytes must be valid UTF-8, otherwise they are
    /// read as Latin-1, which maps every byte to one character and back, so "ANSI" files keep every byte on save.
    /// </summary>
    public static TextFile? Read(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[Math.Min(fs.Length, MaxBytes)];
            int n = 0, r;
            while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
            bool truncated = fs.Length > n;

            Encoding enc;
            string name;
            int skip = 0;
            bool bom = false;
            if (n >= 3 && buf[0] == 0xEF && buf[1] == 0xBB && buf[2] == 0xBF) { enc = new UTF8Encoding(true); name = "UTF-8 BOM"; skip = 3; bom = true; }
            else if (n >= 2 && buf[0] == 0xFF && buf[1] == 0xFE) { enc = new UnicodeEncoding(false, true); name = "UTF-16 LE"; skip = 2; bom = true; }
            else if (n >= 2 && buf[0] == 0xFE && buf[1] == 0xFF) { enc = new UnicodeEncoding(true, true); name = "UTF-16 BE"; skip = 2; bom = true; }
            else
            {
                try
                {
                    // A cut in the middle of a multi-byte character at 256 KB is not an error: check up to the last whole one
                    int len = n;
                    if (truncated)
                    {
                        while (len > 0 && n - len < 3 && (buf[len - 1] & 0xC0) == 0x80) len--;
                        if (len > 0 && buf[len - 1] >= 0xC0) len--;
                    }
                    _ = new UTF8Encoding(false, true).GetString(buf, 0, len);
                    enc = new UTF8Encoding(false);
                    name = "UTF-8";
                }
                catch (DecoderFallbackException)
                {
                    enc = Encoding.Latin1;
                    name = "ANSI";
                }
            }
            string text = enc.GetString(buf, skip, n - skip);
            string eol = text.Contains("\r\n") ? "\r\n" : text.Contains('\n') ? "\n" : "\r\n";
            return new TextFile { Text = text, Encoding = enc, Bom = bom, EncodingName = name, Eol = eol, Truncated = truncated };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Writes <paramref name="text"/> back with the same encoding, BOM and line endings (through a temp file).</summary>
    public void Save(string path, string text)
    {
        string normal = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (Eol != "\n") normal = normal.Replace("\n", Eol);
        byte[] body = Encoding.GetBytes(normal);
        byte[] pre = Bom ? Encoding.GetPreamble() : Array.Empty<byte>();
        var bytes = new byte[pre.Length + body.Length];
        pre.CopyTo(bytes, 0);
        body.CopyTo(bytes, pre.Length);

        string tmp = path + ".pt-save";
        try
        {
            File.WriteAllBytes(tmp, bytes);
            File.Replace(tmp, path, null, ignoreMetadataErrors: true);   // keeps the file's attributes and creation time
        }
        catch (Exception) when (File.Exists(tmp))
        {
            try { File.Delete(tmp); } catch { }
            File.WriteAllBytes(path, bytes);   // e.g. no rights to create a file next to it
        }
    }
}

/// <summary>
/// Quick Look body for text and code: read-only with zoom (Ctrl+wheel, + − 0) until "Edit" (or E, or a double-click),
/// then a plain editor: Ctrl+S saves to the file itself (same encoding and line endings), Esc throws the changes away.
/// Leaving the file with unsaved changes (←/→, closing) saves them. Files over 256 KB stay read-only.
/// </summary>
internal sealed class TextEditView : Grid, IPreviewViewer
{
    private const double BaseFont = 12;
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    private readonly string _path;
    private readonly TextFile _file;
    private readonly TextBox _box;
    private readonly Button _editBtn;
    private readonly StackPanel _editBar;
    private readonly Ellipse _dirtyDot;
    private readonly Border _statusBar;
    private readonly TextBlock _caretText;
    private readonly TextBlock _note;
    private string _savedText;
    private bool _editing;

    public bool IsEditing => _editing;

    /// <summary>Raised after a successful save (Quick Look refreshes its size / line count).</summary>
    public event Action? Saved;

    public TextEditView(string path, TextFile file, bool prose, bool isReference)
    {
        _path = path;
        _file = file;
        _savedText = file.Text;

        _box = new TextBox
        {
            Text = file.Truncated ? file.Text + "\n\n… (preview shows the first 256 KB)" : file.Text,
            IsReadOnly = true,
            IsReadOnlyCaretVisible = false,
            Focusable = false,
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = prose ? TextWrapping.Wrap : TextWrapping.NoWrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
            FontSize = BaseFont,
            Foreground = Pill.Frozen(0xFFE5_E5EA),
            Background = Pill.Frozen(0x59000000),
            BorderBrush = Pill.Frozen(0x14FF_FFFF),
            BorderThickness = new Thickness(1),
            CaretBrush = Pill.Blue,
            SelectionBrush = Pill.Blue,
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(16, 16, 16, 8),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = prose ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto,
            FocusVisualStyle = null
        };
        _box.PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            Zoom(e.Delta > 0 ? 1 : -1);
            e.Handled = true;
        };
        _box.MouseDoubleClick += (_, e) => { if (!_editing && !file.Truncated) { BeginEdit(); e.Handled = true; } };
        _box.TextChanged += (_, _) => UpdateDirty();
        _box.SelectionChanged += (_, _) => UpdateCaret();

        // ---- Floating buttons (top-right of the text) ----------------------------------------
        _editBtn = Pill.Make(Label("", "Edit"), 26, 13, new Thickness(10, 0, 12, 0), 12);
        _editBtn.Focusable = false;
        _editBtn.Background = Pill.Frozen(0xCC2C_2C33);
        _editBtn.BorderBrush = Pill.Frozen(0x2EFF_FFFF);
        Tip(_editBtn, "Edit (E)");
        _editBtn.Click += (_, _) => BeginEdit();
        _editBtn.Visibility = file.Truncated ? Visibility.Collapsed : Visibility.Visible;

        _dirtyDot = new Ellipse { Width = 7, Height = 7, Fill = Pill.Blue, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Hidden };
        Tip(_dirtyDot, "Unsaved changes");
        var cancelBtn = Pill.Make("Cancel", 26, 13, new Thickness(12, 0, 12, 0), 12);
        cancelBtn.Focusable = false;
        cancelBtn.Background = Pill.Frozen(0xCC2C_2C33);
        cancelBtn.Margin = new Thickness(0, 0, 6, 0);
        Tip(cancelBtn, "Discard changes (Esc)");
        cancelBtn.Click += (_, _) => Cancel();
        var saveBtn = Pill.Make("Save", 26, 13, new Thickness(14, 0, 14, 0), 12);
        saveBtn.Focusable = false;
        saveBtn.Background = Pill.Blue;
        saveBtn.Foreground = Brushes.White;
        Tip(saveBtn, "Save (Ctrl+S)");
        saveBtn.Click += (_, _) => { Save(); _box.Focus(); };
        _editBar = new StackPanel { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed, Children = { _dirtyDot, cancelBtn, saveBtn } };

        var floating = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 24, 30, 0),
            Children = { _editBtn, _editBar }
        };

        // ---- Status bar (edit mode) ----------------------------------------------------------
        _caretText = new TextBlock { Foreground = Pill.Muted, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var fmt = new TextBlock
        {
            Text = $"{file.EncodingName}   {(file.Eol == "\r\n" ? "CRLF" : "LF")}",
            Foreground = Pill.Muted,
            FontSize = 11,
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        _note = new TextBlock
        {
            Text = isReference ? "Saves to the original file" : "Saves to the tray's copy",
            Foreground = Pill.Muted,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        var statusRow = new Grid { Children = { new StackPanel { Orientation = Orientation.Horizontal, Children = { _caretText, fmt } }, _note } };
        _statusBar = new Border { Height = 22, Margin = new Thickness(18, 0, 18, 8), Child = statusRow, Visibility = Visibility.Collapsed };

        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(_statusBar, 1);
        Children.Add(_box);
        Children.Add(floating);
        Children.Add(_statusBar);
    }

    public void BeginEdit()
    {
        if (_editing || _file.Truncated) return;
        _editing = true;
        _box.IsReadOnly = false;
        _box.IsReadOnlyCaretVisible = true;
        _box.Focusable = true;
        _editBtn.Visibility = Visibility.Collapsed;
        _editBar.Visibility = Visibility.Visible;
        _statusBar.Visibility = Visibility.Visible;
        _box.Focus();
        UpdateCaret();
    }

    private void EndEdit()
    {
        _editing = false;
        _box.IsReadOnly = true;
        _box.IsReadOnlyCaretVisible = false;
        _box.Focusable = false;
        _editBtn.Visibility = Visibility.Visible;
        _editBar.Visibility = Visibility.Collapsed;
        _statusBar.Visibility = Visibility.Collapsed;
        Window.GetWindow(this)?.Focus();   // keys back to Quick Look (← → Space)
    }

    private bool Dirty => _editing && _box.Text != _savedText;

    /// <summary>Saves; false (and a message in the status bar) when the file can't be written.</summary>
    public bool Save()
    {
        if (!_editing) return true;
        try
        {
            _file.Save(_path, _box.Text);
            _savedText = _box.Text;
            UpdateDirty();
            _note.Text = "Saved";
            _note.Foreground = Pill.Green;
            Saved?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            _note.Text = ex is UnauthorizedAccessException ? "Couldn't save: the file is read-only" : "Couldn't save: the file is in use";
            _note.Foreground = Pill.Frozen(0xFFFF_D60A);
            return false;
        }
    }

    private void Cancel()
    {
        _box.Text = _savedText;
        EndEdit();
    }

    private void UpdateDirty()
    {
        _dirtyDot.Visibility = Dirty ? Visibility.Visible : Visibility.Hidden;
        if (Dirty && _note.Text == "Saved") { _note.Text = "Unsaved changes"; _note.Foreground = Pill.Muted; }
    }

    private void UpdateCaret()
    {
        if (!_editing) return;
        int i = _box.CaretIndex;
        int line = _box.GetLineIndexFromCharacterIndex(i);
        int col = line >= 0 ? i - _box.GetCharacterIndexFromLineIndex(line) : 0;
        _caretText.Text = $"Ln {Math.Max(0, line) + 1}, Col {col + 1}";
    }

    private void Zoom(int dir) => _box.FontSize = Math.Clamp(_box.FontSize + dir * 1.5, 9, 28);

    public bool HandleKey(Key key, ModifierKeys mods)
    {
        if (_editing)
        {
            if (key == Key.S && mods == ModifierKeys.Control) { Save(); return true; }
            if (key == Key.Escape && mods == ModifierKeys.None) { Cancel(); return true; }
            return false;   // everything else is typing (Quick Look leaves it alone while IsEditing)
        }
        switch (key)
        {
            case Key.E when mods == ModifierKeys.None && !_file.Truncated: BeginEdit(); return true;
            case Key.OemPlus: case Key.Add: Zoom(1); return true;
            case Key.OemMinus: case Key.Subtract: Zoom(-1); return true;
            case Key.D0: case Key.NumPad0: _box.FontSize = BaseFont; return true;
        }
        return false;
    }

    /// <summary>Leaving the file (← →, closing Quick Look): unsaved edits are kept, not lost.</summary>
    public void Release()
    {
        if (Dirty) Save();
    }

    private static StackPanel Label(string glyph, string text) => new()
    {
        Orientation = Orientation.Horizontal,
        Children =
        {
            new TextBlock { Text = glyph, FontFamily = IconFont, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) },
            new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center }
        }
    };

    private static void Tip(FrameworkElement fe, string text)
    {
        fe.ToolTip = new ToolTip { Content = text };
        ToolTipService.SetInitialShowDelay(fe, 400);
        System.Windows.Automation.AutomationProperties.SetName(fe, text);
    }
}
