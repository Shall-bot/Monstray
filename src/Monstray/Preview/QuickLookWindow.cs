using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Monstray.Basket;
using Monstray.Timers;
using Path = System.IO.Path;
using Shape = System.Windows.Shapes;

namespace Monstray.Preview;

/// <summary>
/// Quick Look: a large preview of the selected tray item (Space). Zooms out of the card, ← → browse the tray,
/// Enter opens, Space / Esc close. The Convert bubble (accordion of formats) turns images and documents into
/// other types, fully offline; the result is saved next to the original and added to the tray.
/// </summary>
internal sealed class QuickLookWindow : Window
{
    private const double PanelW = 680, PanelH = 420, Pad = 28;

    private readonly IReadOnlyList<BasketItem> _items;
    private int _index;
    private readonly Action<BasketItem> _open, _reveal;
    private readonly Action<int> _onIndexChanged;
    private readonly Action<string> _addToTray;

    private readonly Grid _panel;
    private readonly ScaleTransform _panelScale = new(1, 1);
    private readonly Border _badge;
    private readonly TextBlock _badgeText, _name, _meta, _position;
    private readonly Grid _body;
    private readonly Button _convertBtn, _revealBtn, _openBtn;
    private readonly Canvas _overlay;
    private Border? _bubble;
    private bool _closing;
    private bool _converting;
    private readonly Point _originDip;
    private Border _glass = null!;
    private Border _shadow = null!;
    private readonly Canvas _genieCanvas = new() { IsHitTestVisible = false };
    private Point _panelPos;   // panel's top-left inside the window (the window also covers the path to the card)

    private readonly IReadOnlyList<BasketItem> _selection;
    private bool _applyToSelection = true;

    public QuickLookWindow(IReadOnlyList<BasketItem> items, IReadOnlyList<BasketItem> selection, int index, Point originDip, Rect trayDip, ResourceDictionary styles,
        Action<BasketItem> open, Action<BasketItem> reveal, Action<int> onIndexChanged, Action<string> addToTray)
    {
        _items = items;
        _selection = selection;
        _index = Math.Clamp(index, 0, items.Count - 1);
        _open = open;
        _reveal = reveal;
        _onIndexChanged = onIndexChanged;
        _addToTray = addToTray;
        _originDip = originDip;

        Resources.MergedDictionaries.Add(styles);
        Title = "Monstray Quick Look";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        Width = PanelW + Pad * 2;
        Height = PanelH + Pad * 2;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        PlaceNear(trayDip);

        // ---- header ----
        _badgeText = new TextBlock { FontSize = 10, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        _badge = new Border { CornerRadius = new CornerRadius(6), Padding = new Thickness(7, 3, 7, 3), VerticalAlignment = VerticalAlignment.Center, Child = _badgeText };
        _name = new TextBlock { FontSize = 14, FontWeight = FontWeights.SemiBold, Foreground = Pill.Text, TextTrimming = TextTrimming.CharacterEllipsis };
        _meta = new TextBlock { FontSize = 12, Foreground = Pill.Muted, TextTrimming = TextTrimming.CharacterEllipsis };
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0), Children = { _name, _meta } };

        _convertBtn = Ghost("Convert", Chevron());
        _convertBtn.Click += (_, _) => ToggleBubble();
        _revealBtn = Ghost("Show in folder", null);
        _revealBtn.Click += (_, _) => _reveal(Current);
        _openBtn = Pill.Make("Open", 30, 15, new Thickness(14, 0, 14, 0), 12);
        _openBtn.Background = Pill.Blue;
        _openBtn.Foreground = Brushes.White;
        _openBtn.Margin = new Thickness(0, 0, 8, 0);
        _openBtn.Click += (_, _) => OpenCurrent();
        var closeBtn = Pill.Make(new Shape.Path
        {
            Data = Geometry.Parse("M 0,0 L 9,9 M 9,0 L 0,9"),
            Stroke = Brushes.White,
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        }, 30, 15, new Thickness(0), 12);
        closeBtn.Width = 30;
        closeBtn.Background = Pill.Frozen(0x14FF_FFFF);
        closeBtn.Click += (_, _) => AnimateClose();
        System.Windows.Automation.AutomationProperties.SetName(closeBtn, "Close preview");

        var header = new DockPanel { Height = 56, LastChildFill = true, Margin = new Thickness(16, 0, 12, 0) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { _convertBtn, _revealBtn, _openBtn, closeBtn } };
        DockPanel.SetDock(_badge, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        header.Children.Add(_badge);
        header.Children.Add(right);
        header.Children.Add(titles);

        // ---- body ----
        _body = new Grid { Background = Pill.Frozen(0x38000000), ClipToBounds = true };

        // ---- footer ----
        var hints = new TextBlock { FontSize = 12, Foreground = Pill.Muted, VerticalAlignment = VerticalAlignment.Center };
        void Key(string k) => hints.Inlines.Add(new System.Windows.Documents.InlineUIContainer(new Border
        {
            Background = Pill.Frozen(0x24FF_FFFF),
            BorderBrush = Pill.Frozen(0x2EFF_FFFF),
            BorderThickness = new Thickness(1, 1, 1, 2),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 0, 5, 0),
            Margin = new Thickness(2, 0, 2, -3),
            Child = new TextBlock { Text = k, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White }
        }));
        Key("Space"); hints.Inlines.Add(" close · ");
        Key("←"); Key("→"); hints.Inlines.Add(" browse · ");
        Key("Enter"); hints.Inlines.Add(" open");

        var prev = NavButton("M 6,0 L 0,6 L 6,12", "Previous file");
        prev.Click += (_, _) => Go(-1);
        var next = NavButton("M 0,0 L 6,6 L 0,12", "Next file");
        next.Click += (_, _) => Go(1);
        _position = new TextBlock { FontSize = 12, Foreground = Pill.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        var nav = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { prev, _position, next } };
        var footer = new DockPanel { Height = 44, Margin = new Thickness(14, 0, 12, 0) };
        DockPanel.SetDock(nav, Dock.Right);
        footer.Children.Add(nav);
        footer.Children.Add(hints);

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var hdrBorder = new Border { BorderBrush = Pill.Frozen(0x14FF_FFFF), BorderThickness = new Thickness(0, 0, 0, 1), Child = header };
        var ftrBorder = new Border { BorderBrush = Pill.Frozen(0x14FF_FFFF), BorderThickness = new Thickness(0, 1, 0, 0), Child = footer };
        Grid.SetRow(hdrBorder, 0);
        Grid.SetRow(_body, 1);
        Grid.SetRow(ftrBorder, 2);
        layout.Children.Add(hdrBorder);
        layout.Children.Add(_body);
        layout.Children.Add(ftrBorder);

        var glass = _glass = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Pill.Frozen(0xF51C_1C20),
            BorderBrush = Pill.Frozen(0x24FF_FFFF),
            BorderThickness = new Thickness(1),
            Child = layout
        };
        // Rounded clip for the body's dark fill
        layout.Clip = new RectangleGeometry(new Rect(0, 0, PanelW - 2, PanelH - 2), 9, 9);

        _overlay = new Canvas { ClipToBounds = false };
        _shadow = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Pill.Frozen(0xFF12_1214),
        };
        _panel = new Grid
        {
            Width = PanelW,
            Height = PanelH,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = _panelScale,
            Children = { _shadow, glass, _overlay }
        };

        // The window also covers the way down (or up) to the card, so the genie can pour out of it.
        // Transparent pixels let clicks through, so the bigger window is invisible to the user.
        double panelScrLeft = Left + Pad, panelScrTop = Top + Pad;
        double minX = Math.Min(Left, _originDip.X - 40), maxX = Math.Max(Left + Width, _originDip.X + 40);
        double minY = Math.Min(Top, _originDip.Y - 12), maxY = Math.Max(Top + Height, _originDip.Y + 12);
        Left = minX; Top = minY; Width = maxX - minX; Height = maxY - minY;
        _panelPos = new Point(panelScrLeft - Left, panelScrTop - Top);
        _panel.Margin = new Thickness(_panelPos.X, _panelPos.Y, 0, 0);
        _genieCanvas.Width = Width;
        _genieCanvas.Height = Height;
        _panel.Opacity = 0;   // the open animation brings it in; avoids one full-size frame before it starts
        Content = new Grid { Children = { _panel, _genieCanvas } };

        PreviewKeyDown += OnKey;
        Loaded += (_, _) => { ShowItem(animate: false); AnimateOpen(); };
        Closed += (_, _) => { _viewer?.Release(); _viewer = null; };
        Closed += (_, _) => StopGenie(keepLayer: false);
    }

    private BasketItem Current => _items[_index];
    private IPreviewViewer? _viewer;   // the current body when it reacts to keys (zoom, pages, playback)

    // =====================================================================================
    // Placement & animation
    // =====================================================================================

    private void PlaceNear(Rect tray)
    {
        Rect work = SystemParameters.WorkArea;
        double left = tray.Left + tray.Width / 2 - Width / 2;
        double top = tray.Top - Height + Pad - 12;               // above the tray
        if (top < work.Top) top = tray.Bottom - Pad + 12;         // or below it
        if (top + Height > work.Bottom + Pad) top = work.Top + (work.Height - Height) / 2; // or centred
        Left = Math.Max(work.Left - Pad, Math.Min(left, work.Right - Width + Pad));
        Top = Math.Max(work.Top - Pad, top);
    }

    private static bool ReducedMotion => Ui.Motion.Reduced;

    private const double GenieOpenMs = 440, GenieCloseMs = 360;
    private EventHandler? _genieFrame;
    private Ui.GenieEffect? _genie;
    private double _genieT;

    private void AnimateOpen()
    {
        if (ReducedMotion)
        {
            Ui.Motion.PopIn(_panel, CardOrigin(), CardDrift());   // Low animation: quick pop out of the card's side
            return;
        }
        _panel.Opacity = 0;
        StartOpenGenie();
    }

    /// <summary>Genie out of the card, like the tray out of Gengar. Waits briefly for the preview content first.</summary>
    private async void StartOpenGenie()
    {
        // Give a picture / text a moment (≤ 120 ms) to replace "Loading…", so the genie carries the real content
        for (int i = 0; i < 8 && IsLoadingShown(); i++) await Task.Delay(15);
        if (_closing) return;
        _panel.UpdateLayout();
        _shadow.Opacity = 0;
        RunGenie(0, 1, GenieOpenMs, () =>
        {
            _panel.Opacity = 1;
            _shadow.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        });
    }

    /// <summary>Where the card is, relative to the panel (may lie outside 0..1: the card sits below the panel).</summary>
    private Point CardOrigin() => new(
        Math.Clamp((_originDip.X - Left - _panelPos.X) / PanelW, -0.2, 1.2),
        Math.Clamp((_originDip.Y - Top - _panelPos.Y) / PanelH, -0.4, 1.4));

    private Vector CardDrift()
    {
        double dy = _originDip.Y - Top - (_panelPos.Y + PanelH / 2);
        return new Vector(0, Math.Sign(dy) * 12);
    }

    private bool IsLoadingShown() =>
        _body.Children.OfType<Grid>().FirstOrDefault()?.Children.OfType<TextBlock>().Any(t => t.Text == "Loading\u2026") == true;

    public void AnimateClose()
    {
        if (_closing) return;
        _closing = true;
        CloseBubble();
        if (ReducedMotion || !IsLoaded)
        {
            Ui.Motion.PopOut(_panel, CardOrigin(), CardDrift(), SafeClose);
            return;
        }
        // Still opening: reverse from the current pose. Otherwise pour the panel back into the card.
        double from = _genie != null ? _genieT : 1;
        _shadow.BeginAnimation(OpacityProperty, null);
        _shadow.Opacity = 0;
        RunGenie(from, 0, GenieCloseMs * Math.Max(0.3, from), SafeClose);
    }

    private void RunGenie(double from, double to, double ms, Action done)
    {
        StopGenie(keepLayer: false);
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _panel.BeginAnimation(OpacityProperty, null);
            _panel.Opacity = 1;          // snapshot needs it visible…
            var snap = Ui.GenieEffect.Snapshot(_glass, dpi.DpiScaleX, dpi.DpiScaleY);
            _panel.Opacity = 0;          // …then the genie stands in for it
            _genie = new Ui.GenieEffect(snap, new Rect(_panelPos.X, _panelPos.Y, PanelW, PanelH),
                new Point(_originDip.X - Left, _originDip.Y - Top), new Size(Width, Height), dpi.DpiScaleX, dpi.DpiScaleY);
            _genieCanvas.Children.Add(_genie.Layer);
        }
        catch
        {
            _panel.Opacity = to;
            done();
            return;
        }
        _genieT = from;
        _genie.Apply(from);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _genieFrame = (_, _) =>
        {
            double p = Math.Min(1, clock.Elapsed.TotalMilliseconds / ms);
            _genieT = from + (to - from) * p;
            _genie?.Apply(_genieT);
            if (p >= 1)
            {
                StopGenie(keepLayer: false);
                done();
            }
        };
        CompositionTarget.Rendering += _genieFrame;
    }

    private void StopGenie(bool keepLayer)
    {
        if (_genieFrame != null) CompositionTarget.Rendering -= _genieFrame;
        _genieFrame = null;
        if (!keepLayer) _genieCanvas.Children.Clear();
        _genie = null;
    }

    private void SafeClose()
    {
        try { Close(); } catch { }
    }

    /// <summary>Device-pixel rectangle of the visible panel (for the pet's outside-click check).</summary>
    public Rect GetPanelScreenRectPx()
    {
        try
        {
            if (!IsLoaded) return Rect.Empty;
            return new Rect(_panel.PointToScreen(new Point(0, 0)), _panel.PointToScreen(new Point(PanelW, PanelH)));
        }
        catch { return Rect.Empty; }
    }

    // =====================================================================================
    // Keys & navigation
    // =====================================================================================

    private void OnKey(object sender, KeyEventArgs e)
    {
        // Zoom / page / playback keys go to the current viewer first
        if (_bubble == null && _viewer != null && _viewer.HandleKey(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
            return;
        }
        // Editing a text file: Space, arrows and Enter are typing, not navigation
        if (_viewer is TextEditView { IsEditing: true }) return;
        switch (e.Key)
        {
            case Key.Escape:
                if (_bubble != null) CloseBubble(); else AnimateClose();
                e.Handled = true;
                break;
            case Key.Space:
                AnimateClose();
                e.Handled = true;
                break;
            case Key.Left:
                Go(-1);
                e.Handled = true;
                break;
            case Key.Right:
                Go(1);
                e.Handled = true;
                break;
            case Key.Enter:
                OpenCurrent();
                e.Handled = true;
                break;
        }
    }

    private void OpenCurrent()
    {
        _open(Current);
        AnimateClose();
    }

    private void Go(int delta)
    {
        if (_items.Count < 2 || _converting) return;
        _index = (_index + delta + _items.Count) % _items.Count;
        CloseBubble();
        ShowItem(animate: true, fromRight: delta > 0);
        _onIndexChanged(_index);
    }

    // =====================================================================================
    // Content
    // =====================================================================================

    private void ShowItem(bool animate, bool fromRight = true)
    {
        var item = Current;
        string path = item.FilePath;
        var (bg, fg, label) = BadgeFor(path);
        _badge.Background = bg;
        _badgeText.Foreground = fg;
        _badgeText.Text = label;
        _name.Text = item.DisplayName;
        _meta.Text = item.IsMissing ? "File not found" : $"{FormatSize(item.FileSizeBytes)} · {Describe(path)}";
        _position.Text = $"{_index + 1} of {_items.Count}";

        bool exists = !item.IsMissing;
        _openBtn.IsEnabled = exists;
        _convertBtn.Visibility = exists && FileConverter.GetOptions(path).Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _viewer?.Release();
        _viewer = null;
        var view = new Grid();
        _body.Children.Clear();
        _body.Children.Add(view);
        if (animate && !ReducedMotion)
        {
            var slide = new TranslateTransform(fromRight ? 10 : -10, 0);
            view.RenderTransform = slide;
            slide.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(220)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            view.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
        }

        if (!exists)
        {
            view.Children.Add(Message("This file was moved or deleted."));
            return;
        }
        int token = _index;
        if (Directory.Exists(path)) { view.Children.Add(ListView(FolderRows(path))); _meta.Text = $"Folder · {SafeCount(path)} items"; return; }

        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (FileConverter.IsImage(path)) { LoadImageAsync(path, view, token); return; }
        if (ext == ".zip") { view.Children.Add(ListView(ZipRows(path))); return; }
        if (IsText(ext)) { LoadTextAsync(path, ext, view, token); return; }
        if (ext == ".pdf") { LoadDocumentAsync(path, null, view, token); return; }
        if (FileConverter.IsOfficeDocument(path)) { LoadOfficeAsync(path, ext, view, token); return; }
        if (WinMedia.VideoExts.Contains(ext) || WinMedia.AudioExts.Contains(ext)) { LoadMedia(path, ext, view, token); return; }
        LoadThumbnail(path, ext, view, token);
    }

    private static UIElement Message(string text) => new TextBlock
    {
        Text = text,
        Foreground = Pill.Muted,
        FontSize = 13,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center
    };

    private void LoadImageAsync(string path, Grid view, int token)
    {
        view.Children.Add(Message("Loading…"));
        Task.Run(() =>
        {
            try
            {
                if (path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) throw new NotSupportedException(); // keep its alpha: decode with SkiaSharp below
                var bi = new BitmapImage();
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bi.DecodePixelWidth = 1600;
                bi.StreamSource = fs;
                bi.EndInit();
                bi.Freeze();
                // real pixel size for the label (DecodePixelWidth scales the decoded copy)
                fs.Position = 0;
                var frame = BitmapDecoder.Create(fs, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                return ((BitmapSource?)bi, frame.PixelWidth, frame.PixelHeight);
            }
            catch
            {
                try
                {
                    var bmp = FileConverter.LoadImage(path); // WebP etc. through SkiaSharp
                    return ((BitmapSource?)bmp, bmp.PixelWidth, bmp.PixelHeight);
                }
                catch { return ((BitmapSource?)null, 0, 0); }
            }
        }).ContinueWith(t =>
        {
            if (token != _index || _closing) return;
            var (src, w, h) = t.Result;
            view.Children.Clear();
            if (src == null) { view.Children.Add(Message("This image can't be previewed.")); return; }
            var viewer = new ImageViewer(path, src, previewIsFull: src.PixelWidth >= w);
            _viewer = viewer;
            view.Children.Add(viewer);
            view.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 12, 10),
                CornerRadius = new CornerRadius(6),
                Background = Pill.Frozen(0x73000000),
                Padding = new Thickness(8, 3, 8, 3),
                Child = new TextBlock { Text = $"{w} × {h}", FontSize = 11, Foreground = Brushes.White }
            });
            _meta.Text = $"{FormatSize(Current.FileSizeBytes)} · {Describe(path)} · {w} × {h}";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static readonly HashSet<string> TextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".ini", ".cfg", ".toml", ".cs", ".js", ".ts",
        ".tsx", ".jsx", ".py", ".java", ".c", ".cpp", ".h", ".hpp", ".go", ".rs", ".rb", ".php", ".sh", ".ps1", ".bat", ".cmd",
        ".css", ".scss", ".html", ".htm", ".sql", ".kt", ".swift", ".lua", ".dart", ".vue", ".svelte", ".gitignore", ".env"
    };

    private static bool IsText(string ext) => TextExts.Contains(ext);

    private void LoadTextAsync(string path, string ext, Grid view, int token)
    {
        var item = Current;
        Task.Run(() => TextFile.Read(path)).ContinueWith(t =>
        {
            if (token != _index || _closing) return;
            var file = t.Result;
            if (file == null) { view.Children.Add(Message("This file can't be read.")); return; }
            bool prose = ext is ".txt" or ".md" or ".log";
            var editor = new TextEditView(path, file, prose, isReference: item.Kind != BasketItemKind.Copy);
            editor.Saved += () =>
            {
                item.RefreshSize();
                if (token == _index) _meta.Text = $"{FormatSize(item.FileSizeBytes)} · {Describe(path)}";
            };
            view.Children.Add(editor);
            _viewer = editor;
            int lines = file.Text.Count(c => c == '\n') + 1;
            _meta.Text = $"{FormatSize(Current.FileSizeBytes)} · {Describe(path)} · {lines:N0} lines";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Real pages of a PDF (or of an Office file's cached PDF) with zoom and page keys.</summary>
    private async void LoadDocumentAsync(string pdfPath, UIElement? placeholder, Grid view, int token)
    {
        if (placeholder == null) view.Children.Add(Message("Loading\u2026"));
        var doc = new DocumentViewer();
        doc.PageCountKnown += n =>
        {
            if (token == _index) _meta.Text = $"{FormatSize(Current.FileSizeBytes)} \u00b7 {Describe(Current.FilePath)} \u00b7 {n} page{(n == 1 ? "" : "s")}";
        };
        bool ok = await doc.OpenAsync(pdfPath);
        if (token != _index || _closing) { doc.Release(); return; }
        if (!ok)
        {
            if (placeholder == null) { view.Children.Clear(); LoadThumbnail(Current.FilePath, Path.GetExtension(Current.FilePath).ToLowerInvariant(), view, token); }
            return;
        }
        view.Children.Clear();
        view.Children.Add(doc);
        _viewer = doc;
    }

    /// <summary>Office files: the thumbnail first, then the real pages once Office has made a (cached) PDF.</summary>
    private async void LoadOfficeAsync(string path, string ext, Grid view, int token)
    {
        LoadThumbnail(path, ext, view, token);
        // the thumbnail replaces the view's children when it arrives: add the chip after it
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
        if (token != _index || _closing) return;
        var chip = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 12),
            CornerRadius = new CornerRadius(12),
            Background = Pill.Frozen(0xB31C_1C20),
            Padding = new Thickness(12, 4, 12, 4),
            Child = new TextBlock { Text = "Preparing the full preview with Office\u2026", FontSize = 11.5, Foreground = Pill.Muted }
        };
        view.Children.Add(chip);
        string? pdf = null;
        try { pdf = await FileConverter.OfficePreviewPdfAsync(path); } catch { }
        if (token != _index || _closing) return;
        if (pdf == null)
        {
            view.Children.Remove(chip);
            return;
        }
        LoadDocumentAsync(pdf, chip, view, token);
    }

    /// <summary>Video / audio with play, seek and mute; falls back to the thumbnail when Windows can't play it.</summary>
    private void LoadMedia(string path, string ext, Grid view, int token)
    {
        bool audio = WinMedia.AudioExts.Contains(ext);
        var player = new MediaViewer(path, audio, audio ? Drawer.ThumbnailProvider.GetThumbnail(path, 512) : null);
        player.Failed += msg =>
        {
            if (token != _index || _closing) return;
            player.Release();
            _viewer = null;
            view.Children.Clear();
            LoadThumbnail(path, ext, view, token);
        };
        player.VideoSizeKnown += (w, h) =>
        {
            if (token == _index) _meta.Text = $"{FormatSize(Current.FileSizeBytes)} \u00b7 {Describe(path)} \u00b7 {w} \u00d7 {h}";
        };
        view.Children.Add(player);
        _viewer = player;
    }

    private void LoadThumbnail(string path, string ext, Grid view, int token)
    {
        view.Children.Add(Message("Loading…"));
        // Shell thumbnails are COM objects that want this (STA) thread: render after the window is up.
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (token != _index || _closing) return;
            BitmapSource? thumb = Drawer.ThumbnailProvider.GetThumbnail(path, 768);
            view.Children.Clear();
            if (thumb == null)
            {
                view.Children.Add(Message("No preview for this file type. Press Enter to open it."));
                return;
            }
            var img = new Image { Source = thumb, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(18) };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            view.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = img
            });
            if (ext is ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".wmv")
            {
                view.Children.Add(new Border
                {
                    Width = 56, Height = 56, CornerRadius = new CornerRadius(28),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Background = Pill.Frozen(0x73000000), BorderBrush = Pill.Frozen(0x59FF_FFFF), BorderThickness = new Thickness(1),
                    Child = new Shape.Path { Data = Geometry.Parse("M 0,0 L 14,8 L 0,16 Z"), Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) }
                });
            }
        });
    }

    private static IEnumerable<(bool Folder, string Name, string Size)> ZipRows(string path)
    {
        var rows = new List<(bool, string, string)>();
        try
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var e in zip.Entries.Take(300))
            {
                bool folder = e.FullName.EndsWith('/');
                rows.Add((folder, e.FullName, folder ? "—" : FormatSize(e.Length)));
            }
        }
        catch { rows.Add((false, "This archive can't be read.", "")); }
        return rows;
    }

    private static IEnumerable<(bool Folder, string Name, string Size)> FolderRows(string path)
    {
        var rows = new List<(bool, string, string)>();
        try
        {
            var dir = new DirectoryInfo(path);
            foreach (var d in dir.EnumerateDirectories().Take(150)) rows.Add((true, d.Name + "/", "—"));
            foreach (var f in dir.EnumerateFiles().Take(300)) rows.Add((false, f.Name, FormatSize(f.Length)));
        }
        catch { }
        return rows;
    }

    private static int SafeCount(string path)
    {
        try { return Directory.EnumerateFileSystemEntries(path).Count(); } catch { return 0; }
    }

    private static UIElement ListView(IEnumerable<(bool Folder, string Name, string Size)> rows)
    {
        var stack = new StackPanel();
        foreach (var (folder, name, size) in rows)
        {
            var dock = new DockPanel { Height = 32, Margin = new Thickness(14, 0, 14, 0) };
            var icon = new Shape.Path
            {
                Data = Geometry.Parse(folder ? "M 0,2 L 5,2 L 7,4 L 14,4 L 14,12 L 0,12 Z" : "M 2,0 L 9,0 L 12,3 L 12,14 L 2,14 Z"),
                Stroke = folder ? Pill.Frozen(0xFFFF_D60A) : Pill.Muted,
                StrokeThickness = 1.4,
                Width = 16, Height = 14, Stretch = Stretch.Uniform,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            var sizeText = new TextBlock { Text = size, FontSize = 12, Foreground = Pill.Muted, VerticalAlignment = VerticalAlignment.Center, MinWidth = 70, TextAlignment = TextAlignment.Right };
            DockPanel.SetDock(icon, Dock.Left);
            DockPanel.SetDock(sizeText, Dock.Right);
            dock.Children.Add(icon);
            dock.Children.Add(sizeText);
            dock.Children.Add(new TextBlock { Text = name, FontSize = 12, Foreground = Pill.Text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            stack.Children.Add(new Border { BorderBrush = Pill.Frozen(0x0FFF_FFFF), BorderThickness = new Thickness(0, 0, 0, 1), Child = dock });
        }
        return new Border
        {
            Margin = new Thickness(40, 18, 40, 18),
            CornerRadius = new CornerRadius(8),
            Background = Pill.Frozen(0x4D000000),
            BorderBrush = Pill.Frozen(0x14FF_FFFF),
            BorderThickness = new Thickness(1),
            Child = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = stack }
        };
    }

    // =====================================================================================
    // Convert bubble (accordion)
    // =====================================================================================

    private void ToggleBubble()
    {
        if (_bubble != null) { CloseBubble(); return; }
        var groups = FileConverter.GetOptions(Current.FilePath);
        if (groups.Count == 0) return;

        const double bubbleW = 270;
        var status = new TextBlock { FontSize = 11.5, Foreground = Pill.Muted, TextWrapping = TextWrapping.Wrap };
        var statusRow = new Border
        {
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(8),
            Background = Pill.Frozen(0x0FFF_FFFF),
            Visibility = Visibility.Collapsed,
            Child = status
        };

        var sections = new StackPanel();
        var bodies = new List<(Border Body, double FullH, Shape.Path Chevron)>();
        var allChips = new List<Button>();

        for (int g = 0; g < groups.Count; g++)
        {
            var group = groups[g];
            var chevron = new Shape.Path
            {
                Data = Geometry.Parse("M 0,0 L 4,4 L 8,0"),
                Stroke = Pill.Muted,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform(g == 0 ? 180 : 0),
                Margin = new Thickness(8, 0, 0, 0)
            };
            // bubble 270 - padding 12 - border 2 - button padding 20 = 236 usable; keep a margin so the chevron is never clipped
            var headRow = new DockPanel { Width = bubbleW - 46 };
            DockPanel.SetDock(chevron, Dock.Right);
            headRow.Children.Add(chevron);
            headRow.Children.Add(new TextBlock
            {
                Text = $"{group.Title}  ",
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Pill.Text,
                Inlines = { new System.Windows.Documents.Run($"{group.Targets.Count}") { Foreground = Pill.Muted, FontWeight = FontWeights.Normal, FontSize = 11.5 } }
            });
            var head = Pill.Make(headRow, 28, 8, new Thickness(10, 0, 10, 0), 12);
            head.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            head.Focusable = false;

            var chips = new WrapPanel { Margin = new Thickness(6, 2, 0, 4) };
            foreach (var target in group.Targets)
            {
                var chip = Pill.Chip(target.Label, false);
                chip.Margin = new Thickness(0, 0, 6, 6);
                chip.IsEnabled = target.Available;
                if (!target.Available) chip.Opacity = 0.4;
                chip.Click += async (_, _) => await RunConvert(target, chip, status, statusRow, allChips);
                System.Windows.Automation.AutomationProperties.SetName(chip, $"Convert to {target.Label}");
                chips.Children.Add(chip);
                allChips.Add(chip);
            }
            var bodyStack = new StackPanel { Children = { chips } };
            if (group.Note != null)
            {
                bodyStack.Children.Add(new TextBlock { Text = group.Note, FontSize = 11, Foreground = Pill.Muted, Margin = new Thickness(8, 0, 0, 6), TextWrapping = TextWrapping.Wrap });
            }
            // The section's height is measured once; opening animates a clipping box to that height, so the text
            // slides into view at its real size instead of being stretched.
            bodyStack.Measure(new Size(bubbleW - 14, double.PositiveInfinity));
            double fullH = Math.Ceiling(bodyStack.DesiredSize.Height) + 2; // measured before it inherits the window font: keep a hair of slack
            var body = new Border { ClipToBounds = true, Height = g == 0 ? fullH : 0, Opacity = g == 0 ? 1 : 0, Child = bodyStack, VerticalAlignment = VerticalAlignment.Top };
            bodies.Add((body, fullH, chevron));
            int idx = g;
            head.Click += (_, _) =>
            {
                // Accordion: one section open at a time
                for (int i = 0; i < bodies.Count; i++)
                {
                    bool open = i == idx && bodies[i].Body.Height < bodies[i].FullH / 2;
                    var dur = TimeSpan.FromMilliseconds(ReducedMotion ? 120 : 220);
                    var ease = new QuinticEase { EasingMode = EasingMode.EaseOut };
                    bodies[i].Body.BeginAnimation(HeightProperty, new DoubleAnimation(open ? bodies[i].FullH : 0, dur) { EasingFunction = ease });
                    bodies[i].Body.BeginAnimation(OpacityProperty, new DoubleAnimation(open ? 1 : 0, TimeSpan.FromMilliseconds(dur.TotalMilliseconds * (open ? 1 : 0.6))) { EasingFunction = ease });
                    ((RotateTransform)bodies[i].Chevron.RenderTransform).BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(open ? 180 : 0, dur) { EasingFunction = ease });
                }
            };
            sections.Children.Add(head);
            sections.Children.Add(body);
            if (g < groups.Count - 1) sections.Children.Add(new Border { Height = 1, Background = Pill.Frozen(0x12FF_FFFF), Margin = new Thickness(6, 1, 6, 1) });
        }

        // Several cards selected (and this one among them): the choice can apply to all of them
        var batch = _selection.Where(i => !i.IsMissing).ToList();
        bool canBatch = batch.Count > 1 && batch.Any(i => i.Id == Current.Id);
        UIElement? scopeRow = null;
        if (canBatch)
        {
            var one = Pill.Segment("This file");
            var all = Pill.Segment($"All {batch.Count} selected");
            void Sync() { Pill.SetOn(one, !_applyToSelection); Pill.SetOn(all, _applyToSelection); }
            one.Click += (_, _) => { _applyToSelection = false; Sync(); };
            all.Click += (_, _) => { _applyToSelection = true; Sync(); };
            Sync();
            var bar = Pill.Bar(new[] { one, all });
            bar.HorizontalAlignment = HorizontalAlignment.Left;
            bar.Margin = new Thickness(8, 0, 0, 8);
            scopeRow = bar;
        }

        var content = new StackPanel
        {
            Children =
            {
                new TextBlock { Text = "Convert to", FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Pill.Text, Margin = new Thickness(10, 2, 0, 0) },
                new TextBlock { Text = "Saved next to the original · works offline", FontSize = 11, Foreground = Pill.Muted, Margin = new Thickness(10, 1, 0, 8) },
                sections,
                statusRow
            }
        };
        if (scopeRow != null) content.Children.Insert(2, scopeRow);
        // Progress / result line sits right under the title, so a tall accordion never pushes it off the panel
        content.Children.Remove(statusRow);
        statusRow.Margin = new Thickness(4, 0, 4, 8);
        content.Children.Insert(2, statusRow);

        var bubble = new Border
        {
            Width = bubbleW,
            CornerRadius = new CornerRadius(12),
            Background = Pill.Frozen(0xFA26_262B),
            BorderBrush = Pill.Frozen(0x2EFF_FFFF),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 10, 6, 8),
            Child = content,
            RenderTransformOrigin = new Point(0.85, 0),
            RenderTransform = new ScaleTransform(1, 1)
        };

        // Bubble hangs below the Convert button, its tail pointing at the button
        Point btn = _convertBtn.TranslatePoint(new Point(0, 0), _panel);
        double btnCx = btn.X + _convertBtn.ActualWidth / 2;
        double left = Math.Min(PanelW - bubbleW - 10, btnCx - bubbleW * 0.85);
        double top = btn.Y + _convertBtn.ActualHeight + 6;
        var holder = new Grid();
        holder.Children.Add(bubble);
        Canvas.SetLeft(holder, left);
        Canvas.SetTop(holder, top);
        _overlay.Children.Add(holder);
        _bubble = bubble;

        // Grows out of the Convert button (top-right): smooth ease-out, short in Low animation
        var st = (ScaleTransform)bubble.RenderTransform;
        var bEase = new QuinticEase { EasingMode = EasingMode.EaseOut };
        var bDur = TimeSpan.FromMilliseconds(ReducedMotion ? 130 : 200);
        double from = ReducedMotion ? 0.96 : 0.9;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(from, 1, bDur) { EasingFunction = bEase });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(from, 1, bDur) { EasingFunction = bEase });
        holder.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(bDur.TotalMilliseconds * 0.7)) { EasingFunction = bEase });
    }

    private void CloseBubble()
    {
        if (_bubble == null || _converting) return;
        _overlay.Children.Clear();
        _bubble = null;
    }

    private async Task RunConvert(ConvertTarget target, Button chip, TextBlock status, Border statusRow, List<Button> chips)
    {
        if (_converting) return;
        _converting = true;
        var item = Current;
        var batch = _selection.Where(i => !i.IsMissing).ToList();
        bool many = _applyToSelection && batch.Count > 1 && batch.Any(i => i.Id == item.Id);
        object oldContent = chip.Content;
        foreach (var c in chips) c.IsEnabled = false;
        chip.Content = "\u2026";
        statusRow.Visibility = Visibility.Visible;
        status.Inlines.Clear();
        string what = target.Op switch
        {
            ConvertOp.CopyText => "Reading the text",
            ConvertOp.Extract => "Extracting",
            _ when target.Engine == ConvertEngine.Archive => "Zipping",
            ConvertOp.Half or ConvertOp.MaxEdge1920 or ConvertOp.MaxEdge1280 => "Resizing",
            ConvertOp.Compress => "Compressing",
            _ => $"Converting to {target.Label}"
        };
        bool office = target.Engine is ConvertEngine.Word or ConvertEngine.Excel or ConvertEngine.PowerPoint;
        status.Text = what + (many ? $" ({batch.Count} files)" : "") + "\u2026" + (office ? " with your Office app, can take a few seconds" : "");

        void Done(string message, string? reveal)
        {
            status.Text = "";
            status.Inlines.Add(new System.Windows.Documents.Run("\u2713 ") { Foreground = Pill.Green, FontWeight = FontWeights.Bold });
            status.Inlines.Add(new System.Windows.Documents.Run(message) { Foreground = Pill.Text });
            if (reveal == null) return;
            var link = new System.Windows.Documents.Hyperlink(new System.Windows.Documents.Run("Show")) { Foreground = Pill.Frozen(0xFF8A_B8FF) };
            link.Click += (_, _) => Drawer.DrawerWindow.RevealPath(reveal);
            status.Inlines.Add(new System.Windows.Documents.Run(" "));
            status.Inlines.Add(link);
        }

        try
        {
            if (many)
            {
                var progress = new Progress<int>(n => status.Text = $"{what}\u2026 {n} of {batch.Count}");
                var (outputs, skipped) = await FileConverter.ConvertManyAsync(batch.Select(i => i.FilePath).ToList(), target, progress);
                string skippedNote = skipped > 0 ? $" {skipped} skipped (not this kind of file)." : "";
                if (target.Op == ConvertOp.CopyText)
                {
                    CopyText(outputs.FirstOrDefault() ?? "");
                    Done("Text copied to the clipboard." + skippedNote, null);
                }
                else
                {
                    foreach (string o in outputs) _addToTray(o);
                    Done(outputs.Count == 1
                        ? $"Saved {Path.GetFileName(outputs[0])}, added to the tray.{skippedNote}"
                        : $"{outputs.Count} files saved next to the originals, added to the tray.{skippedNote}", outputs.FirstOrDefault());
                }
            }
            else
            {
                var pct = target.Engine == ConvertEngine.Media
                    ? new Progress<double>(p => status.Text = $"{what}\u2026 {p:0}%")
                    : null;
                string result = await FileConverter.ConvertAsync(item.FilePath, target, default, pct);
                if (target.Op == ConvertOp.CopyText)
                {
                    if (string.IsNullOrWhiteSpace(result)) throw new InvalidDataException("no text was found in this picture.");
                    CopyText(result);
                    int lines = result.Split('\n').Length;
                    Done($"Copied {lines} line{(lines == 1 ? "" : "s")} of text to the clipboard.", null);
                }
                else
                {
                    _addToTray(result);
                    Done($"Saved {Path.GetFileName(result)}, added to the tray.", result);
                }
            }
        }
        catch (Exception ex)
        {
            status.Text = "";
            status.Inlines.Add(new System.Windows.Documents.Run("Couldn't finish: ") { Foreground = Pill.Frozen(0xFFFF_D60A), FontWeight = FontWeights.SemiBold });
            status.Inlines.Add(new System.Windows.Documents.Run(Friendly(ex)) { Foreground = Pill.Text });
        }
        finally
        {
            chip.Content = oldContent;
            foreach (var c in chips) c.IsEnabled = true;
            _converting = false;
        }
    }

    private static void CopyText(string text)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try { Clipboard.SetText(text.Replace("\n", "\r\n")); return; }
            catch (System.Runtime.InteropServices.COMException) { System.Threading.Thread.Sleep(60); } // clipboard busy
        }
    }

    private static string Friendly(Exception ex)
    {
        if (ex is AggregateException agg && agg.InnerException != null) ex = agg.InnerException;
        return ex switch
        {
            UnauthorizedAccessException => "no permission to write in that folder.",
            FileNotFoundException => "the file is no longer there.",
            TimeoutException => ex.Message,
            System.Runtime.InteropServices.COMException => "Office could not open or save this file.",
            _ => ex.Message
        };
    }

    // =====================================================================================
    // Helpers
    // =====================================================================================

    private static Button Ghost(string text, UIElement? trailing)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        if (trailing != null) content.Children.Add(trailing);
        var b = Pill.Make(content, 30, 15, new Thickness(12, 0, 12, 0), 12);
        b.Background = Pill.Frozen(0x14FF_FFFF);
        b.BorderBrush = Pill.Frozen(0x1AFF_FFFF);
        b.Margin = new Thickness(0, 0, 8, 0);
        return b;
    }

    private static UIElement Chevron() => new Shape.Path
    {
        Data = Geometry.Parse("M 0,0 L 4,4 L 8,0"),
        Stroke = Pill.Text,
        StrokeThickness = 1.6,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(7, 1, 0, 0)
    };

    private static Button NavButton(string data, string name)
    {
        var b = Pill.Make(new Shape.Path
        {
            Data = Geometry.Parse(data),
            Stroke = Brushes.White,
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        }, 28, 14, new Thickness(0), 12);
        b.Width = 28;
        b.Focusable = false;
        b.Background = Pill.Frozen(0x14FF_FFFF);
        System.Windows.Automation.AutomationProperties.SetName(b, name);
        return b;
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        double kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb.ToString("0", CultureInfo.InvariantCulture)} KB";
        double mb = kb / 1024.0;
        if (mb < 1024) return $"{mb.ToString("0.0", CultureInfo.InvariantCulture)} MB";
        return $"{(mb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)} GB";
    }

    internal static string Describe(string path)
    {
        if (Directory.Exists(path)) return "Folder";
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".png" => "PNG image", ".jpg" or ".jpeg" => "JPEG image", ".webp" => "WebP image", ".gif" => "GIF image",
            ".bmp" => "Bitmap image", ".tif" or ".tiff" => "TIFF image", ".ico" => "Icon",
            ".pdf" => "PDF document", ".doc" or ".docx" => "Word document", ".rtf" => "Rich text", ".odt" => "OpenDocument text",
            ".xls" or ".xlsx" or ".xlsm" => "Excel workbook", ".csv" => "CSV table", ".ods" => "OpenDocument sheet",
            ".ppt" or ".pptx" => "PowerPoint deck", ".odp" => "OpenDocument slides",
            ".zip" => "ZIP archive", ".txt" => "Plain text", ".md" => "Markdown",
            ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".wmv" => "Video",
            ".mp3" or ".wav" or ".flac" or ".m4a" => "Audio",
            "" => "File",
            _ => ext.TrimStart('.').ToUpperInvariant() + " file"
        };
    }

    private static (Brush Bg, Brush Fg, string Label) BadgeFor(string path)
    {
        string ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        if (Directory.Exists(path)) ext = "DIR";
        if (ext.Length > 4) ext = ext[..4];
        if (ext.Length == 0) ext = "FILE";
        string e = "." + ext.ToLowerInvariant();
        if (FileConverter.IsImage(path)) return (Pill.Frozen(0x3D40_C8E0), Pill.Frozen(0xFFA5_ECF7), ext);
        return e switch
        {
            ".pdf" => (Pill.Frozen(0x3DFF_6961), Pill.Frozen(0xFFFF_B4AE), ext),
            ".zip" or ".rar" or ".7z" => (Pill.Frozen(0x33FF_D60A), Pill.Frozen(0xFFFF_E566), ext),
            ".doc" or ".docx" or ".rtf" or ".odt" => (Pill.Frozen(0x425E_9EFF), Pill.Frozen(0xFFBB_D5FF), ext),
            ".xls" or ".xlsx" or ".xlsm" or ".csv" or ".ods" => (Pill.Frozen(0x3D30_D158), Pill.Frozen(0xFFA8_F0BE), ext),
            ".ppt" or ".pptx" or ".odp" => (Pill.Frozen(0x3DFF_9F0A), Pill.Frozen(0xFFFF_D29A), ext),
            ".mp4" or ".mov" or ".mkv" or ".avi" or ".webm" or ".wmv" => (Pill.Frozen(0x425E_9EFF), Pill.Frozen(0xFFBB_D5FF), ext),
            _ => (Pill.Frozen(0x2EE5_E5EA), Pill.Frozen(0xFFF2_F2F7), ext)
        };
    }
}
