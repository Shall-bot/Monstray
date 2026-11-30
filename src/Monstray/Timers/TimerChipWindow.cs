using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Monstray.Interop;

namespace Monstray.Timers;

/// <summary>
/// Floating pill above Gengar while a timer runs and the tray is closed: the time (with a small ring) on the
/// left and the number of files in the tray on the right, so it replaces the pet's own count badge.
/// Also shows the "Focus complete" message when a phase ends. Click-through, never takes focus, follows the pet.
/// </summary>
internal sealed class TimerChipWindow : Window
{
    private const double MiniSize = 14, MiniThickness = 2.5;
    private static readonly double MiniCircum = Math.PI * (MiniSize - MiniThickness) / MiniThickness;

    private readonly TimerService _svc;
    private readonly Window _pet;
    private readonly Func<bool> _trayOpen;
    private readonly Func<int> _fileCount;
    private readonly Border _countCell;
    private readonly TextBlock _countText;
    private readonly Ellipse _miniFg;
    private readonly TextBlock _time;
    private readonly Border _timeChip;
    private readonly Border _messageChip;
    private readonly TextBlock _messageText;
    private readonly DispatcherTimer _messageTimer;
    private bool _soundOn;

    public TimerChipWindow(TimerService svc, Window pet, Func<bool> trayOpen, Func<int> fileCount, bool sound)
    {
        _svc = svc;
        _pet = pet;
        _trayOpen = trayOpen;
        _fileCount = fileCount;
        _soundOn = sound;

        Title = "Monstray Timer";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        IsHitTestVisible = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        _miniFg = new Ellipse
        {
            Width = MiniSize,
            Height = MiniSize,
            StrokeThickness = MiniThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeDashCap = PenLineCap.Round,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(-90)
        };
        var miniBg = new Ellipse { Width = MiniSize, Height = MiniSize, StrokeThickness = MiniThickness, Stroke = Pill.Frozen(0x2EFF_FFFF) };
        _time = new TextBlock { Foreground = Pill.Text, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        var timePart = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(7, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { new Grid { Width = MiniSize, Height = MiniSize, Children = { miniBg, _miniFg } }, _time }
        };
        // Right cell: files in the tray (the pet's own badge hides while this pill is up)
        _countText = new TextBlock { Foreground = Pill.Text, FontSize = 12, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _countCell = new Border
        {
            MinWidth = 28,
            Padding = new Thickness(6, 0, 6, 0),
            Background = Pill.Frozen(0x14FF_FFFF),
            BorderBrush = Pill.Frozen(0x24FF_FFFF),
            BorderThickness = new Thickness(1, 0, 0, 0),
            Child = _countText
        };
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(_countCell, 1);
        row.Children.Add(timePart);
        row.Children.Add(_countCell);
        // The cell's fill must follow the pill's rounded right end
        row.Clip = null;
        _timeChip = MakeChip(row, new Thickness(0));
        _timeChip.SizeChanged += (_, e) =>
        {
            double w = e.NewSize.Width - 2, h = e.NewSize.Height - 2; // inside the 1px border
            if (w > 0 && h > 0) row.Clip = new RectangleGeometry(new Rect(0, 0, w, h), h / 2, h / 2);
        };

        _messageText = new TextBlock { Foreground = Pill.Text, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        var check = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M 1,6.5 L 5,10.5 L 13,2"),
            Stroke = Pill.Green,
            StrokeThickness = 2,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center
        };
        _messageChip = MakeChip(new StackPanel { Orientation = Orientation.Horizontal, Children = { check, _messageText } }, new Thickness(12, 0, 14, 0));
        _messageChip.Visibility = Visibility.Collapsed;

        // Both chips stack in one column; the message sits above the time
        Content = new StackPanel { Margin = new Thickness(18), Children = { _messageChip, _timeChip } };
        _messageChip.Margin = new Thickness(0, 0, 0, 6);

        _messageTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _messageTimer.Tick += (_, _) => { _messageTimer.Stop(); _messageChip.Visibility = Visibility.Collapsed; Sync(); };

        SourceInitialized += (_, _) =>
        {
            // Click-through, no activation, hidden from Alt+Tab
            IntPtr h = new WindowInteropHelper(this).Handle;
            long ex = NativeMethods.GetWindowLongPtr(h, -20).ToInt64();
            NativeMethods.SetWindowLongPtr(h, -20, new IntPtr(ex | NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW));
        };
        SizeChanged += (_, _) => Reposition();

        _svc.Changed += OnChanged;
        _svc.Finished += OnFinished;
        _pet.LocationChanged += (_, _) => Reposition();
        Closed += (_, _) => { _svc.Changed -= OnChanged; _svc.Finished -= OnFinished; _messageTimer.Stop(); };
    }

    private static Border MakeChip(UIElement child, Thickness pad)
    {
        return new Border
        {
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = Pill.Frozen(0xE622_2227),
            BorderBrush = Pill.Frozen(0x2EFF_FFFF),
            BorderThickness = new Thickness(1),
            Padding = pad,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = child
        };
    }

    public void SetSound(bool on) => _soundOn = on;

    private void OnChanged() => Dispatcher.InvokeAsync(Sync);

    private void OnFinished(string title, string detail)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _messageText.Text = $"{title} · {detail}";
            _messageChip.Visibility = Visibility.Visible;
            _messageTimer.Stop();
            _messageTimer.Start();
            if (_soundOn) { try { System.Media.SystemSounds.Asterisk.Play(); } catch { } }
            Sync();
        });
    }

    /// <summary>Call when the tray opens or closes: the chip hides while the tray is up.</summary>
    public void Sync()
    {
        // Rides on Gengar: hidden with him ("Hide Gengar", or asleep during full-screen apps).
        bool petShown = _pet.Visibility == Visibility.Visible;
        bool wantTime = petShown && _svc.IsActive && !_trayOpen();
        bool wantMessage = petShown && _messageChip.Visibility == Visibility.Visible && !_trayOpen();

        if (wantTime)
        {
            int files = _fileCount();
            _countCell.Visibility = files > 0 ? Visibility.Visible : Visibility.Collapsed;
            _countText.Text = files > 99 ? "99+" : files.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _time.Text = _svc.Mode == TimerMode.Stopwatch ? TimerService.FormatTime(Math.Floor(_svc.DisplaySeconds)) : TimerService.FormatTime(_svc.DisplaySeconds);
            Brush color = _svc.Mode switch
            {
                TimerMode.Pomodoro => _svc.Phase switch { PomoPhase.Focus => Pill.Blue, PomoPhase.ShortBreak => Pill.Green, _ => Pill.Purple },
                TimerMode.Stopwatch => Pill.Cyan,
                _ => Pill.Blue
            };
            _miniFg.Stroke = color;
            double frac = Math.Clamp(_svc.Fraction, 0, 1);
            _miniFg.StrokeDashArray = new DoubleCollection { Math.Max(0.001, frac * MiniCircum - 0.8), MiniCircum * 2 };
            _miniFg.Visibility = frac <= 0.001 ? Visibility.Collapsed : Visibility.Visible;
        }
        _timeChip.Visibility = wantTime ? Visibility.Visible : Visibility.Collapsed;

        bool show = wantTime || wantMessage;
        if (show)
        {
            if (!IsVisible) { Show(); }
            Reposition();
        }
        else if (IsVisible)
        {
            Hide();
        }
    }

    private void Reposition()
    {
        if (!IsVisible || ActualWidth <= 0) return;
        Rect work = SystemParameters.WorkArea;
        double inset = 18; // transparent margin around the chips
        double left = _pet.Left + _pet.Width / 2 - ActualWidth / 2;
        // Same height as the old count badge above Gengar's head (badge spans pet.Top+4..+24): pill bottom at pet.Top+12
        const double overlap = 12;
        double top = _pet.Top - ActualHeight + inset + overlap;
        if (top < work.Top) top = _pet.Top + _pet.Height - inset + 2; // pet at the top of the screen: go below it
        Left = Math.Max(work.Left, Math.Min(left, work.Right - ActualWidth));
        Top = top;
    }
}
