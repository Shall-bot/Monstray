using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Monstray.Timers;
using Shape = System.Windows.Shapes;

namespace Monstray.Preview;

/// <summary>A Quick Look body that reacts to keys (zoom, pages, playback). Returns true when it used the key.</summary>
internal interface IPreviewViewer
{
    bool HandleKey(Key key, ModifierKeys mods);
    void Release();
}

// =====================================================================================================
// Zoom & pan
// =====================================================================================================

/// <summary>
/// Shows one element fitted to the view, with zoom around the pointer (mouse wheel, + / − / 0, double-click)
/// and drag-to-pan while zoomed. Never zooms out below "fit". Raises <see cref="ZoomChanged"/> so the owner can
/// load a sharper version of the content.
/// </summary>
internal sealed class ZoomView : Grid
{
    public const double MaxZoom = 8;

    private readonly Border _wrapper;
    private readonly MatrixTransform _xf = new(Matrix.Identity);
    private readonly Border _chip;
    private readonly TextBlock _chipText;
    private readonly DispatcherTimer _chipHide;
    private Point? _panFrom;
    private Matrix _panStart;

    public double Zoom => _xf.Matrix.M11;
    public event Action<double>? ZoomChanged;

    public ZoomView(UIElement content, Thickness margin)
    {
        ClipToBounds = true;
        Background = Brushes.Transparent;   // hit-testable everywhere for wheel / drag
        _wrapper = new Border { Child = content, Padding = margin, RenderTransform = _xf };
        Children.Add(_wrapper);

        _chipText = new TextBlock { FontSize = 11, Foreground = Brushes.White };
        _chip = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12, 0, 0, 10),
            CornerRadius = new CornerRadius(6),
            Background = Pill.Frozen(0x8C000000),
            Padding = new Thickness(8, 3, 8, 3),
            Child = _chipText,
            Opacity = 0,
            IsHitTestVisible = false
        };
        Children.Add(_chip);
        _chipHide = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1100) };
        _chipHide.Tick += (_, _) => { _chipHide.Stop(); _chip.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(200))); };

        MouseWheel += (_, e) =>
        {
            ZoomAt(e.GetPosition(this), e.Delta > 0 ? 1.2 : 1 / 1.2);
            e.Handled = true;
        };
        MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2)
            {
                if (Zoom > 1.01) Reset(); else ZoomAt(e.GetPosition(this), 2.5);
                e.Handled = true;
                return;
            }
            if (Zoom <= 1.01) return;
            _panFrom = e.GetPosition(this);
            _panStart = _xf.Matrix;
            CaptureMouse();
            Cursor = Cursors.SizeAll;
            e.Handled = true;
        };
        MouseMove += (_, e) =>
        {
            if (_panFrom is not Point from) return;
            var p = e.GetPosition(this);
            var m = _panStart;
            m.Translate(p.X - from.X, p.Y - from.Y);
            _xf.Matrix = Clamp(m);
        };
        MouseLeftButtonUp += (_, _) => EndPan();
        LostMouseCapture += (_, _) => EndPan();
        SizeChanged += (_, _) => _xf.Matrix = Clamp(_xf.Matrix);
        Cursor = Cursors.Arrow;
    }

    public UIElement Content => _wrapper.Child;

    private void EndPan()
    {
        if (_panFrom == null) return;
        _panFrom = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        Cursor = Zoom > 1.01 ? Cursors.Hand : Cursors.Arrow;
    }

    public void ZoomAt(Point p, double factor)
    {
        double target = Math.Clamp(Zoom * factor, 1, MaxZoom);
        factor = target / Zoom;
        if (Math.Abs(factor - 1) < 0.001) { ShowChip(); return; }
        var m = _xf.Matrix;
        m.ScaleAt(factor, factor, p.X, p.Y);
        _xf.Matrix = Clamp(m);
        Cursor = Zoom > 1.01 ? Cursors.Hand : Cursors.Arrow;
        ShowChip();
        ZoomChanged?.Invoke(Zoom);
    }

    public void ZoomCenter(double factor) => ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), factor);

    public void Reset()
    {
        _xf.Matrix = Matrix.Identity;
        Cursor = Cursors.Arrow;
        ShowChip();
        ZoomChanged?.Invoke(1);
    }

    /// <summary>Keeps the zoomed content covering the view (no empty gaps when panning).</summary>
    private Matrix Clamp(Matrix m)
    {
        double s = Math.Max(1, m.M11), w = ActualWidth, h = ActualHeight;
        m = new Matrix(s, 0, 0, s, m.OffsetX, m.OffsetY);
        m.OffsetX = Math.Min(0, Math.Max(w - w * s, m.OffsetX));
        m.OffsetY = Math.Min(0, Math.Max(h - h * s, m.OffsetY));
        if (s <= 1.0001) m = Matrix.Identity;
        return m;
    }

    private void ShowChip()
    {
        _chipText.Text = Zoom <= 1.01 ? "Fit" : $"{Zoom * 100:0}%";
        _chip.BeginAnimation(OpacityProperty, null);
        _chip.Opacity = 1;
        _chipHide.Stop();
        _chipHide.Start();
    }

    /// <summary>+ / − / 0 (also on the number pad).</summary>
    public bool HandleZoomKey(Key key)
    {
        switch (key)
        {
            case Key.OemPlus: case Key.Add: ZoomCenter(1.25); return true;
            case Key.OemMinus: case Key.Subtract: ZoomCenter(1 / 1.25); return true;
            case Key.D0: case Key.NumPad0: Reset(); return true;
        }
        return false;
    }
}

/// <summary>A picture with zoom; reloads at full resolution the first time it is zoomed past the fitted size.</summary>
internal sealed class ImageViewer : Grid, IPreviewViewer
{
    private readonly ZoomView _zoom;
    private readonly Image _img;
    private readonly string _path;
    private bool _fullLoaded;

    public ImageViewer(string path, BitmapSource preview, bool previewIsFull)
    {
        _path = path;
        _fullLoaded = previewIsFull;
        _img = new Image { Source = preview, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly };
        RenderOptions.SetBitmapScalingMode(_img, BitmapScalingMode.HighQuality);
        _zoom = new ZoomView(_img, new Thickness(12));
        _zoom.ZoomChanged += z => { if (z > 1.2 && !_fullLoaded) LoadFull(); };
        Children.Add(_zoom);
    }

    private async void LoadFull()
    {
        _fullLoaded = true;
        var full = await Task.Run(() =>
        {
            try
            {
                var bmp = FileConverter.LoadImage(_path);
                int longest = Math.Max(bmp.PixelWidth, bmp.PixelHeight);
                return longest > 6000 ? FileConverter.Scale(bmp, 6000.0 / longest) : bmp;   // cap the memory
            }
            catch { return null; }
        });
        if (full != null)
        {
            _img.StretchDirection = StretchDirection.Both;
            _img.Source = full;
        }
    }

    public bool HandleKey(Key key, ModifierKeys mods) => _zoom.HandleZoomKey(key);
    public void Release() { }
}

// =====================================================================================================
// Documents (PDF, and Office files through a cached PDF)
// =====================================================================================================

/// <summary>
/// The real pages of a PDF, drawn by Windows' PDF renderer, one page at a time with zoom; the page is re-drawn
/// sharper when zoomed in. ↑ ↓ / Page Up / Page Down or the arrows at the bottom change page.
/// </summary>
internal sealed class DocumentViewer : Grid, IPreviewViewer
{
    private readonly ZoomView _zoom;
    private readonly Image _page;
    private readonly TextBlock _pageText;
    private readonly Border _pager;
    private Windows.Data.Pdf.PdfDocument? _doc;
    private uint _index;
    private int _renderToken;
    private readonly DispatcherTimer _sharpen;

    public event Action<uint>? PageCountKnown;

    public DocumentViewer()
    {
        _page = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        RenderOptions.SetBitmapScalingMode(_page, BitmapScalingMode.HighQuality);
        _zoom = new ZoomView(_page, new Thickness(18, 14, 18, 14));
        Children.Add(_zoom);

        _pageText = new TextBlock { FontSize = 11.5, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 8, 0) };
        var prev = PagerButton("M 0,6 L 6,0 L 12,6", () => GoTo((int)_index - 1));
        var next = PagerButton("M 0,0 L 6,6 L 12,0", () => GoTo((int)_index + 1));
        _pager = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 10),
            CornerRadius = new CornerRadius(14),
            Background = Pill.Frozen(0xB31C_1C20),
            BorderBrush = Pill.Frozen(0x24FF_FFFF),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 2, 4, 2),
            Visibility = Visibility.Collapsed,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { prev, _pageText, next } }
        };
        Children.Add(_pager);

        // When zoomed, re-draw the page at the zoomed size once the wheel stops
        _sharpen = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _sharpen.Tick += (_, _) => { _sharpen.Stop(); _ = RenderAsync(); };
        _zoom.ZoomChanged += _ => { _sharpen.Stop(); _sharpen.Start(); };
        SizeChanged += (_, e) => { if (_doc != null && e.PreviousSize.Width > 0) { _sharpen.Stop(); _sharpen.Start(); } };
    }

    private static Button PagerButton(string data, Action click)
    {
        var b = Pill.Make(new Shape.Path
        {
            Data = Geometry.Parse(data),
            Stroke = Brushes.White,
            StrokeThickness = 1.8,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        }, 24, 12, new Thickness(0), 12);
        b.Width = 24;
        b.Focusable = false;
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>Opens a PDF and shows its first page. Returns false when Windows can't read it.</summary>
    public async Task<bool> OpenAsync(string pdfPath)
    {
        try
        {
            _doc = await Task.Run(() => WinPdf.OpenAsync(pdfPath));
        }
        catch { return false; }
        if (_doc.PageCount == 0) return false;
        _index = 0;
        _pager.Visibility = _doc.PageCount > 1 ? Visibility.Visible : Visibility.Collapsed;
        PageCountKnown?.Invoke(_doc.PageCount);
        await RenderAsync();
        return true;
    }

    private void GoTo(int index)
    {
        if (_doc == null) return;
        int n = (int)_doc.PageCount;
        index = Math.Clamp(index, 0, n - 1);
        if (index == _index) return;
        _index = (uint)index;
        _zoom.Reset();
        _ = RenderAsync();
    }

    private async Task RenderAsync()
    {
        if (_doc == null) return;
        int token = ++_renderToken;
        _pageText.Text = $"Page {_index + 1} of {_doc.PageCount}";
        double dpi = 1.25;
        try { dpi = VisualTreeHelper.GetDpi(this).DpiScaleX; } catch { }
        double viewW = Math.Max(400, ActualWidth - 36);
        uint width = (uint)Math.Clamp(viewW * dpi * Math.Max(1, _zoom.Zoom), 600, 5000);
        try
        {
            var bmp = await WinPdf.RenderPageAsync(_doc, _index, width);
            if (token != _renderToken) return;
            _page.Source = bmp;
        }
        catch { }
    }

    public bool HandleKey(Key key, ModifierKeys mods)
    {
        switch (key)
        {
            case Key.Down: case Key.PageDown: GoTo((int)_index + 1); return true;
            case Key.Up: case Key.PageUp: GoTo((int)_index - 1); return true;
            case Key.Home: GoTo(0); return true;
            case Key.End: if (_doc != null) GoTo((int)_doc.PageCount - 1); return true;
        }
        return _zoom.HandleZoomKey(key);
    }

    public void Release()
    {
        _sharpen.Stop();
        _doc = null;
    }
}

// =====================================================================================================
// Video & audio
// =====================================================================================================

/// <summary>
/// Plays video and audio in the preview: click the picture or K to play / pause, the bar to seek, J / L for
/// −/+ 5 s, M to mute. Starts playing on open, like macOS Quick Look.
/// </summary>
internal sealed class MediaViewer : Grid, IPreviewViewer
{
    private readonly MediaElement _media;
    private readonly Slider _seek;
    private readonly TextBlock _time;
    private readonly Shape.Path _playIcon;
    private readonly Shape.Path _muteIcon;
    private readonly DispatcherTimer _tick;
    private readonly Border _bigPlay;
    private bool _playing, _seeking, _ready;

    public event Action<string>? Failed;
    public event Action<int, int>? VideoSizeKnown;

    private static readonly Geometry PlayGeo = Geometry.Parse("M 0,0 L 10,6 L 0,12 Z");
    private static readonly Geometry PauseGeo = Geometry.Parse("M 0,0 L 3.5,0 L 3.5,12 L 0,12 Z M 6.5,0 L 10,0 L 10,12 L 6.5,12 Z");
    private static readonly Geometry SoundGeo = Geometry.Parse("M 0,4 L 3,4 L 7,0 L 7,12 L 3,8 L 0,8 Z M 9,3 Q 11,6 9,9");
    private static readonly Geometry MutedGeo = Geometry.Parse("M 0,4 L 3,4 L 7,0 L 7,12 L 3,8 L 0,8 Z M 9,4 L 13,8 M 13,4 L 9,8");

    public MediaViewer(string path, bool audioOnly, ImageSource? cover)
    {
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        _media = new MediaElement
        {
            LoadedBehavior = MediaState.Manual,
            UnloadedBehavior = MediaState.Close,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(12, 12, 12, 6),
            Source = new Uri(Path.GetFullPath(path)),
            Volume = 0.8
        };
        var stage = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Hand };
        if (audioOnly)
        {
            stage.Children.Add(cover != null
                ? new Image { Source = cover, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(40) }
                : new Shape.Path
                {
                    Data = Geometry.Parse("M 6,22 A 4,4 0 1 1 6,21.9 M 10,22 L 10,2 L 24,0 L 24,18 M 20,18 A 4,4 0 1 1 20,17.9"),
                    Stroke = Pill.Muted, StrokeThickness = 2, Width = 80, Height = 80, Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                });
        }
        stage.Children.Add(_media);
        _bigPlay = new Border
        {
            Width = 56, Height = 56, CornerRadius = new CornerRadius(28),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Background = Pill.Frozen(0x8C000000), BorderBrush = Pill.Frozen(0x59FF_FFFF), BorderThickness = new Thickness(1),
            IsHitTestVisible = false, Opacity = 0,
            Child = new Shape.Path { Data = Geometry.Parse("M 0,0 L 14,8 L 0,16 Z"), Fill = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 0) }
        };
        stage.Children.Add(_bigPlay);
        stage.MouseLeftButtonUp += (_, _) => TogglePlay();
        Grid.SetRow(stage, 0);
        Children.Add(stage);

        // ---- control bar ----
        _playIcon = new Shape.Path { Data = PauseGeo, Fill = Brushes.White, Width = 10, Height = 12, Stretch = Stretch.Uniform };
        var playBtn = Pill.Make(_playIcon, 28, 14, new Thickness(0), 12);
        playBtn.Width = 28;
        playBtn.Focusable = false;
        playBtn.Background = Pill.Frozen(0x1FFF_FFFF);
        playBtn.Click += (_, _) => TogglePlay();

        _seek = new Slider
        {
            Minimum = 0,
            Maximum = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 10, 0),
            Focusable = false,
            IsMoveToPointEnabled = true
        };
        if (Ui.MenuTheme.Resources["PtSlider"] is Style sliderStyle) _seek.Style = sliderStyle;
        _seek.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) => _seeking = true));
        _seek.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) => { _seeking = false; SeekTo(_seek.Value); }));
        _seek.PreviewMouseLeftButtonUp += (_, _) => { if (!_seeking) SeekTo(_seek.Value); };

        _time = new TextBlock { FontSize = 11.5, Foreground = Pill.Muted, VerticalAlignment = VerticalAlignment.Center, MinWidth = 86, TextAlignment = TextAlignment.Right };
        _muteIcon = new Shape.Path { Data = SoundGeo, Stroke = Brushes.White, Fill = Brushes.White, StrokeThickness = 1.4, Width = 14, Height = 12, Stretch = Stretch.Uniform };
        var muteBtn = Pill.Make(_muteIcon, 28, 14, new Thickness(0), 12);
        muteBtn.Width = 28;
        muteBtn.Focusable = false;
        muteBtn.Margin = new Thickness(8, 0, 0, 0);
        muteBtn.Click += (_, _) => ToggleMute();

        var bar = new DockPanel { Margin = new Thickness(14, 0, 14, 10), Height = 30 };
        DockPanel.SetDock(playBtn, Dock.Left);
        DockPanel.SetDock(muteBtn, Dock.Right);
        DockPanel.SetDock(_time, Dock.Right);
        bar.Children.Add(playBtn);
        bar.Children.Add(muteBtn);
        bar.Children.Add(_time);
        bar.Children.Add(_seek);
        Grid.SetRow(bar, 1);
        Children.Add(bar);

        _tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _tick.Tick += (_, _) => UpdateTime();

        _media.MediaOpened += (_, _) =>
        {
            _ready = true;
            if (_media.NaturalDuration.HasTimeSpan) _seek.Maximum = Math.Max(0.1, _media.NaturalDuration.TimeSpan.TotalSeconds);
            if (_media.NaturalVideoWidth > 0) VideoSizeKnown?.Invoke(_media.NaturalVideoWidth, _media.NaturalVideoHeight);
            UpdateTime();
        };
        _media.MediaEnded += (_, _) =>
        {
            _media.Pause();
            _media.Position = TimeSpan.Zero;
            SetPlaying(false);
        };
        _media.MediaFailed += (_, e) => Failed?.Invoke(e.ErrorException?.Message ?? "Windows can't play this file.");
        Loaded += (_, _) => { _media.Play(); SetPlaying(true); _tick.Start(); };
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        _playIcon.Data = playing ? PauseGeo : PlayGeo;
        _bigPlay.BeginAnimation(OpacityProperty, new DoubleAnimation(playing ? 0 : 1, TimeSpan.FromMilliseconds(140)));
    }

    private void TogglePlay()
    {
        if (_playing) _media.Pause(); else _media.Play();
        SetPlaying(!_playing);
    }

    private void ToggleMute()
    {
        _media.IsMuted = !_media.IsMuted;
        _muteIcon.Data = _media.IsMuted ? MutedGeo : SoundGeo;
    }

    private void SeekTo(double seconds)
    {
        if (!_ready) return;
        _media.Position = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, _seek.Maximum));
        UpdateTime();
    }

    private void UpdateTime()
    {
        if (!_ready) return;
        double pos = _media.Position.TotalSeconds;
        if (!_seeking) _seek.Value = Math.Min(pos, _seek.Maximum);
        string Fmt(double s) => TimerService.FormatTime(Math.Floor(s));
        _time.Text = $"{Fmt(pos)} / {Fmt(_seek.Maximum)}";
    }

    public bool HandleKey(Key key, ModifierKeys mods)
    {
        switch (key)
        {
            case Key.K: case Key.MediaPlayPause: TogglePlay(); return true;
            case Key.J: SeekTo(_media.Position.TotalSeconds - 5); return true;
            case Key.L: SeekTo(_media.Position.TotalSeconds + 5); return true;
            case Key.M: ToggleMute(); return true;
        }
        return false;
    }

    public void Release()
    {
        _tick.Stop();
        try { _media.Stop(); _media.Close(); } catch { }
    }
}

/// <summary>Text / code preview: Ctrl+wheel or + / − / 0 change the font size (9–28 pt).</summary>
internal sealed class TextZoom : IPreviewViewer
{
    private readonly TextBox _box;
    private const double Base = 12;

    public TextZoom(TextBox box)
    {
        _box = box;
        box.PreviewMouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
            Step(e.Delta > 0 ? 1 : -1);
            e.Handled = true;
        };
    }

    private void Step(int dir) => _box.FontSize = Math.Clamp(_box.FontSize + dir * 1.5, 9, 28);

    public bool HandleKey(Key key, ModifierKeys mods)
    {
        switch (key)
        {
            case Key.OemPlus: case Key.Add: Step(1); return true;
            case Key.OemMinus: case Key.Subtract: Step(-1); return true;
            case Key.D0: case Key.NumPad0: _box.FontSize = Base; return true;
        }
        return false;
    }

    public void Release() { }
}
