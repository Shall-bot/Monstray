using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Monstray.Interop;
using Monstray.Timers;

namespace Monstray.Notes;

/// <summary>Colours a note can have: an accent (dots, caret) and a dark tint for its sticky note. No red, by design.</summary>
internal static class NoteColors
{
    public static readonly string[] Keys = { "blue", "green", "purple", "yellow", "cyan", "gray" };

    public static Brush Of(string key) => key switch
    {
        "green" => Pill.Green,
        "purple" => Pill.Purple,
        "yellow" => Pill.Frozen(0xFFFF_D60A),
        "cyan" => Pill.Cyan,
        "gray" => Pill.Frozen(0xFF8E_8E93),
        _ => Pill.Blue
    };

    /// <summary>Sticky-note background: the dark glass, tinted with the note's colour.</summary>
    public static Brush Tint(string key) => key switch
    {
        "green" => Pill.Frozen(0xF51F_2E24),
        "purple" => Pill.Frozen(0xF52A_2236),
        "yellow" => Pill.Frozen(0xF530_2B1A),
        "cyan" => Pill.Frozen(0xF51B_2C30),
        "gray" => Pill.Frozen(0xF526_262B),
        _ => Pill.Frozen(0xF51F_2A3A)
    };

    /// <summary>Body text on the tint: a light shade of the same colour.</summary>
    public static Brush Ink(string key) => key switch
    {
        "green" => Pill.Frozen(0xFFDC_EBE0),
        "purple" => Pill.Frozen(0xFFE6_DEF0),
        "yellow" => Pill.Frozen(0xFFF0_E9D2),
        "cyan" => Pill.Frozen(0xFFD8_ECEF),
        "gray" => Pill.Frozen(0xFFE4_E4E7),
        _ => Pill.Frozen(0xFFDF_E6EF)
    };

    public static string Next(string key)
    {
        int i = Array.IndexOf(Keys, key);
        return Keys[(i + 1) % Keys.Length];
    }
}

/// <summary>
/// The sticky notes on the desktop. Any number of notes can be out at once; each stays out (always on top, editable)
/// until it is sent back with ↩, also across restarts: <see cref="RestoreAll"/> reopens them where they were.
/// </summary>
internal static class StickyNotes
{
    private static readonly Dictionary<string, StickyNoteWindow> OpenWindows = new();
    private static bool _hiddenForFullscreen;

    public static bool IsOpen(Note n) => OpenWindows.ContainsKey(n.Id);

    public static int Count => OpenWindows.Count;

    public static void RestoreAll()
    {
        foreach (var n in NoteStore.Current.Notes.Where(n => n.Sticky).ToList())
        {
            Show(n, null, dragNow: false, activate: false);
        }
    }

    /// <summary>
    /// Opens (or brings forward) the note's sticky window. With <paramref name="grabDip"/> the title bar appears under
    /// that point; <paramref name="dragNow"/> keeps following the mouse until the button is released.
    /// </summary>
    public static StickyNoteWindow Show(Note n, Point? grabDip, bool dragNow, bool activate = true)
    {
        if (OpenWindows.TryGetValue(n.Id, out var existing))
        {
            if (activate) existing.Activate();
            return existing;
        }
        if (grabDip is Point g)
        {
            n.X = g.X - 60;
            n.Y = g.Y - 14;
        }
        if (!n.Sticky)
        {
            n.Sticky = true;
            NoteStore.Current.Touch(n);
        }
        var w = new StickyNoteWindow(n);
        OpenWindows[n.Id] = w;
        w.Closed += (_, _) => OpenWindows.Remove(n.Id);
        if (!activate) w.ShowActivated = false;
        if (_hiddenForFullscreen) w.Visibility = Visibility.Hidden;
        w.Show();
        if (dragNow) w.FollowMouseUntilRelease();
        else if (activate) w.FocusText();
        return w;
    }

    /// <summary>
    /// Several notes dragged out of the tray together: the one under the pointer follows it, the others fan out
    /// behind it (down and to the right) where it is dropped. Notes already on the desktop just come to the front.
    /// </summary>
    public static void PullOut(IReadOnlyList<Note> notes, Note held, Point grabDip)
    {
        var lead = Show(held, IsOpen(held) ? null : grabDip, dragNow: !IsOpen(held));
        int i = 1;
        foreach (var n in notes)
        {
            if (ReferenceEquals(n, held)) continue;
            if (IsOpen(n)) { OpenWindows[n.Id].Activate(); continue; }
            n.X = lead.Left + 28 * i;
            n.Y = lead.Top + 28 * i;
            n.Sticky = true;
            NoteStore.Current.Touch(n);
            Show(n, null, dragNow: false, activate: false);
            i++;
        }
        lead.FocusText();
    }

    /// <summary>Back into the tray: the window closes, the note stays.</summary>
    public static void Dock(Note n)
    {
        n.Sticky = false;
        NoteStore.Current.Touch(n);
        if (OpenWindows.TryGetValue(n.Id, out var w)) w.Close();
    }

    /// <summary>Same repair as for Gengar: back above normal app windows if Windows left them below.</summary>
    public static void EnsureTopmost()
    {
        foreach (var w in OpenWindows.Values)
        {
            var h = new WindowInteropHelper(w).Handle;
            if (h != IntPtr.Zero && w.IsVisible) NativeMethods.EnsureTopmost(h);
        }
    }

    /// <summary>Full-screen game / video / presentation: step aside like Gengar does, come back afterwards.</summary>
    public static void SetFullscreenHidden(bool hide)
    {
        if (_hiddenForFullscreen == hide) return;
        _hiddenForFullscreen = hide;
        foreach (var w in OpenWindows.Values)
        {
            w.Visibility = hide ? Visibility.Hidden : Visibility.Visible;
            if (!hide)
            {
                var h = new WindowInteropHelper(w).Handle;
                if (h != IntPtr.Zero) NativeMethods.EnsureTopmost(h, force: true);
            }
        }
    }
}

/// <summary>
/// One sticky note: a dark card tinted with the note's colour, its title on top and the editable text below.
/// The controls (colour, fold, back to the tray) and the resize corner only appear while the pointer is over it.
/// Drag the title bar to move it; double-click the title to rename it. Always on top, hidden from Alt+Tab and the
/// taskbar. Edits go straight to the shared <see cref="NoteStore"/>, so the tray shows them too (and the other way round).
/// </summary>
internal sealed class StickyNoteWindow : Window
{
    private const double TitleH = 32, MinW = 170, MinH = 96;

    private readonly Note _note;
    private readonly NoteStore _store = NoteStore.Current;
    private readonly NoteBodyEditor _body;
    private readonly TextBlock _title;
    private readonly TextBox _titleEdit;
    private readonly Ellipse _colorDot;
    private readonly Button _foldBtn;
    private readonly StackPanel _controls;
    private readonly Thumb _resize;
    private readonly Border _card;
    private bool _syncing;

    public Note Note => _note;

    /// <summary>Tests: what the note's text box shows (everything after the title).</summary>
    internal string BodyText => _body.Text;

    public StickyNoteWindow(Note note)
    {
        _note = note;
        Title = "Monstray Note";
        WindowStyle = WindowStyle.None;
        // Resizable from every edge and corner like a normal window (see OnWndProc); no visible frame
        ResizeMode = ResizeMode.CanResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        UseLayoutRounding = true;
        Resources.MergedDictionaries.Add(Drawer.DrawerWindow.SharedStyles.Value); // scroll bars, tooltips
        MinWidth = MinW;
        MaxWidth = 900;
        MaxHeight = 900;
        StateChanged += (_, _) => { if (WindowState != WindowState.Normal) WindowState = WindowState.Normal; }; // no Win+↑ maximise

        Width = Math.Max(MinW, note.W);
        Height = note.Collapsed ? TitleH + 2 : Math.Max(MinH, note.H);
        PlaceOnScreen();

        var iconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");

        // ---- Title bar: title (drag to move, double-click to rename) + hover controls -------------------
        _title = new TextBlock
        {
            Foreground = Pill.Text,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _titleEdit = new TextBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = Pill.Text,
            CaretBrush = Pill.Blue,
            SelectionBrush = Pill.Blue,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            FocusVisualStyle = null
        };
        _titleEdit.TextChanged += (_, _) => Commit();
        _titleEdit.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Escape or Key.Down) { EndRename(); _body.Focus(); e.Handled = true; }
        };
        _titleEdit.LostKeyboardFocus += (_, _) => EndRename();

        _colorDot = new Ellipse { Width = 10, Height = 10 };
        var colorBtn = IconButton(_colorDot, "Colour");
        colorBtn.Click += (_, _) =>
        {
            _note.Color = NoteColors.Next(_note.Color);
            _store.Touch(_note, this);
            ApplyColor();
        };
        _foldBtn = IconButton(Glyph("", iconFont), "Fold to the title");
        _foldBtn.Click += (_, _) => SetCollapsed(!_note.Collapsed);
        var dockBtn = IconButton(Glyph("", iconFont), "Back to the tray");
        dockBtn.Click += (_, _) => StickyNotes.Dock(_note);
        _controls = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 0, 5, 0), Opacity = 0, Children = { colorBtn, _foldBtn, dockBtn } };

        var titleBar = new Grid { Height = TitleH, Background = Brushes.Transparent, Cursor = Cursors.SizeAll };
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var titleHost = new Grid { Margin = new Thickness(12, 0, 0, 0), Children = { _title, _titleEdit } };
        Grid.SetColumn(_controls, 1);
        titleBar.Children.Add(titleHost);
        titleBar.Children.Add(_controls);
        titleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (_titleEdit.IsVisible) return;
            if (e.ClickCount == 2) { BeginRename(); e.Handled = true; return; }
            try { DragMove(); } catch { }
            SavePlacement();
        };

        // ---- Body --------------------------------------------------------------------------------------
        _body = new NoteBodyEditor(12.5, NoteColors.Ink(note.Color), "Write something, or type [] for a checklist", new Thickness(12, 0, 10, 12));
        _body.Changed += Commit;
        var bodyHost = new Grid { Children = { _body } };

        // Resize corner (hover only)
        _resize = new Thumb { Width = 16, Height = 16, Cursor = Cursors.SizeNWSE, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 3, 3), Opacity = 0 };
        _resize.Template = GripTemplate();
        _resize.DragDelta += (_, e) =>
        {
            Width = Math.Max(MinW, Width + e.HorizontalChange);
            if (!_note.Collapsed) Height = Math.Max(MinH, Height + e.VerticalChange);
        };
        _resize.DragCompleted += (_, _) => SavePlacement();

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(bodyHost, 1);
        Grid.SetRow(_resize, 1);
        layout.Children.Add(titleBar);
        layout.Children.Add(bodyHost);
        layout.Children.Add(_resize);

        _card = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderBrush = Pill.Frozen(0x29FF_FFFF),
            BorderThickness = new Thickness(1),
            Child = layout
        };
        Content = _card;

        LoadText();
        ApplyColor();
        ApplyCollapsed();

        // Controls fade in while the pointer is over the note
        MouseEnter += (_, _) => FadeControls(1);
        MouseLeave += (_, _) => { if (!_titleEdit.IsVisible) FadeControls(0); };

        SourceInitialized += (_, _) =>
        {
            // Hidden from Alt+Tab like the rest of Monstray
            IntPtr h = new WindowInteropHelper(this).Handle;
            long ex = NativeMethods.GetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE).ToInt64();
            NativeMethods.SetWindowLongPtr(h, NativeMethods.GWL_EXSTYLE, new IntPtr(ex | NativeMethods.WS_EX_TOOLWINDOW));
            HwndSource.FromHwnd(h)?.AddHook(OnWndProc);
        };
        _store.Changed += OnStoreChanged;
        Closed += (_, _) => _store.Changed -= OnStoreChanged;
    }

    private const int WM_NCHITTEST = 0x0084, WM_EXITSIZEMOVE = 0x0232;
    private const int HTLEFT = 10, HTRIGHT = 11, HTTOP = 12, HTTOPLEFT = 13, HTTOPRIGHT = 14, HTBOTTOM = 15, HTBOTTOMLEFT = 16, HTBOTTOMRIGHT = 17;
    private const double EdgeDip = 6;   // grab zone along every edge

    /// <summary>
    /// Edges and corners resize the note (Windows does the sizing, so it feels like any window); a folded note only
    /// gets wider or narrower. The end of a move or resize saves the new placement.
    /// </summary>
    private IntPtr OnWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_NCHITTEST)
        {
            int x = unchecked((short)(lParam.ToInt64() & 0xFFFF));
            int y = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
            if (!NativeMethods.GetWindowRect(hwnd, out var r)) return IntPtr.Zero;
            double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            int e = (int)Math.Ceiling(EdgeDip * dpi);
            bool left = x < r.left + e, right = x >= r.right - e;
            bool top = y < r.top + e, bottom = y >= r.bottom - e;
            if (_note.Collapsed) top = bottom = false;
            int hit = (top, bottom, left, right) switch
            {
                (true, _, true, _) => HTTOPLEFT,
                (true, _, _, true) => HTTOPRIGHT,
                (_, true, true, _) => HTBOTTOMLEFT,
                (_, true, _, true) => HTBOTTOMRIGHT,
                (true, _, _, _) => HTTOP,
                (_, true, _, _) => HTBOTTOM,
                (_, _, true, _) => HTLEFT,
                (_, _, _, true) => HTRIGHT,
                _ => 0
            };
            if (hit != 0)
            {
                handled = true;
                return new IntPtr(hit);
            }
        }
        else if (msg == WM_EXITSIZEMOVE)
        {
            SavePlacement();
        }
        return IntPtr.Zero;
    }

    public void FocusText()
    {
        Dispatcher.BeginInvoke(() =>
        {
            Activate();
            if (!_note.Collapsed) _body.FocusEnd();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>Pulled out of the tray: the note hangs on the pointer until the mouse button is released.</summary>
    public void FollowMouseUntilRelease()
    {
        if (Mouse.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
        SavePlacement();
        FocusText();
    }

    private void LoadText()
    {
        var (t, b) = Note.Split(_note.Text);
        _syncing = true;
        _title.Text = t.Length > 0 ? t : "Untitled";
        _title.Foreground = t.Length > 0 ? Pill.Text : Pill.Frozen(0x99FF_FFFF);
        if (!_titleEdit.IsVisible) _titleEdit.Text = t;
        _body.SetText(b);   // keeps the caret on its line
        _syncing = false;
    }

    private void Commit()
    {
        if (_syncing) return;
        string title = _titleEdit.IsVisible ? _titleEdit.Text : Note.Split(_note.Text).Title;
        _store.SetText(_note, Note.Join(title, _body.Text), this);
        if (_titleEdit.IsVisible) { _title.Text = title.Length > 0 ? title : "Untitled"; }
    }

    private void BeginRename()
    {
        _titleEdit.Text = Note.Split(_note.Text).Title;
        _title.Visibility = Visibility.Hidden;
        _titleEdit.Visibility = Visibility.Visible;
        Activate();
        _titleEdit.Focus();
        _titleEdit.SelectAll();
    }

    private void EndRename()
    {
        if (!_titleEdit.IsVisible) return;
        _titleEdit.Visibility = Visibility.Collapsed;
        _title.Visibility = Visibility.Visible;
        LoadText();
        if (!IsMouseOver) FadeControls(0);
    }

    private void OnStoreChanged(Note? n, object? source)
    {
        if (n == null)
        {
            if (_store.Find(_note.Id) == null) Close(); // deleted from the tray
            return;
        }
        if (!ReferenceEquals(n, _note) || ReferenceEquals(source, this)) return;
        LoadText();
        ApplyColor();
    }

    private void ApplyColor()
    {
        _card.Background = NoteColors.Tint(_note.Color);
        _body.SetInk(NoteColors.Ink(_note.Color));
        _colorDot.Fill = NoteColors.Of(_note.Color);
    }

    private void FadeControls(double to)
    {
        var dur = TimeSpan.FromMilliseconds(Ui.Motion.Reduced ? 0 : 140);
        _controls.BeginAnimation(OpacityProperty, new DoubleAnimation(to, dur));
        _resize.BeginAnimation(OpacityProperty, new DoubleAnimation(_note.Collapsed ? 0 : to, dur));
        _controls.IsHitTestVisible = to > 0;
    }

    private void SetCollapsed(bool collapsed)
    {
        if (!collapsed && _note.Collapsed) Height = Math.Max(MinH, _note.H);
        if (collapsed && !_note.Collapsed) _note.H = Height;
        _note.Collapsed = collapsed;
        ApplyCollapsed();
        _store.Touch(_note, this, notify: false);
        if (!collapsed) FocusText();
    }

    private void ApplyCollapsed()
    {
        bool c = _note.Collapsed;
        ((FrameworkElement)_body.Parent).Visibility = c ? Visibility.Collapsed : Visibility.Visible;
        MinHeight = c ? TitleH + 2 : MinH;
        MaxHeight = c ? TitleH + 2 : 900;
        if (c) Height = TitleH + 2;
        if (_foldBtn.Content is TextBlock g) g.Text = c ? "" : "";
        if (_foldBtn.ToolTip is ToolTip tt) tt.Content = c ? "Unfold" : "Fold to the title";
    }

    private void SavePlacement()
    {
        _note.X = Left;
        _note.Y = Top;
        _note.W = Width;
        if (!_note.Collapsed) _note.H = Height;
        _store.Touch(_note, this, notify: false);
    }

    /// <summary>Remembered spot, kept on a screen that still exists; new notes go to the top-right of the work area.</summary>
    private void PlaceOnScreen()
    {
        Rect work = SystemParameters.WorkArea;
        double vl = SystemParameters.VirtualScreenLeft, vt = SystemParameters.VirtualScreenTop;
        double vr = vl + SystemParameters.VirtualScreenWidth, vb = vt + SystemParameters.VirtualScreenHeight;
        double x = double.IsNaN(_note.X) ? work.Right - Width - 24 - StickyNotes.Count * 28 : _note.X;
        double y = double.IsNaN(_note.Y) ? work.Top + 24 + StickyNotes.Count * 28 : _note.Y;
        Left = Math.Max(vl, Math.Min(x, vr - 60));
        Top = Math.Max(vt, Math.Min(y, vb - TitleH - 8));
    }

    private static TextBlock Glyph(string g, FontFamily font) =>
        new() { Text = g, FontFamily = font, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };

    private static Button IconButton(object content, string tip)
    {
        var b = Pill.Make(content, 22, 6, new Thickness(0), 11);
        b.Width = 22;
        b.Focusable = false;
        b.Foreground = Pill.Frozen(0xFFC7_C7CC);
        b.Cursor = Cursors.Arrow;
        b.ToolTip = new ToolTip { Content = tip };
        ToolTipService.SetInitialShowDelay(b, 400);
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        return b;
    }

    private static ControlTemplate GripTemplate()
    {
        // Two short diagonal strokes in the corner
        var path = new FrameworkElementFactory(typeof(Path));
        path.SetValue(Path.DataProperty, Geometry.Parse("M 13,6 L 6,13 M 13,10 L 10,13"));
        path.SetValue(Shape.StrokeProperty, Pill.Frozen(0x80FF_FFFF));
        path.SetValue(Shape.StrokeThicknessProperty, 1.2);
        path.SetValue(Shape.StrokeStartLineCapProperty, PenLineCap.Round);
        path.SetValue(Shape.StrokeEndLineCapProperty, PenLineCap.Round);
        var bg = new FrameworkElementFactory(typeof(Grid));
        bg.SetValue(Panel.BackgroundProperty, Brushes.Transparent);
        bg.AppendChild(path);
        return new ControlTemplate(typeof(Thumb)) { VisualTree = bg };
    }
}
