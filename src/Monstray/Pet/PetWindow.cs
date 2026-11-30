using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Monstray.Basket;
using Monstray.Drawer;
using Monstray.Drop;
using Monstray.Interop;

namespace Monstray.Pet;

public sealed class PetWindow : Window
{
    private const double NormalWidth = 88;
    private const double NormalHeight = 82;
    private const double CatchWidth = 116;
    private const double CatchHeight = 108;

    private static readonly double[] WalkTiltAngles = { 0.0, -2.6, -3.2, -1.4, 0.0, 2.6, 3.2, 1.4 };
    private static readonly double[] WalkHopOffsets = { 0.0, -1.2, -1.8, -0.6, 0.0, -1.2, -1.8, -0.6 };

    private readonly SessionManager _session;
    private readonly BasketStore _store;
    private readonly IngestService _ingest;
    private readonly DispatcherTimer _animTimer;
    private readonly Random _rng = new();

    private readonly Border _catchHitboxBorder;
    private readonly Image _spriteImage;
    private readonly RotateTransform _walkRotateTransform;
    private readonly TranslateTransform _walkTranslateTransform;
    private readonly Border _countBadge;
    // Digits are drawn as a geometry centred on their ink bounds, so "1" .. "99+" sit exactly
    // in the middle of the pill (a TextBlock centres the line box, which leaves digits off-centre).
    private readonly System.Windows.Shapes.Path _countGlyph;
    private int _lastBadgeCount;
    private readonly Border _statusBanner;
    private readonly TextBlock _statusText;

    private TrayIconManager? _trayIcon;
    private QuickCatchGestureService? _quickCatchGesture;
    private DrawerWindow? _activeDrawer;   // the tray that is open (or opening)
    private DrawerWindow? _closingDrawer;  // a tray that is being sucked back into the pet
    private bool _isDrawerShown; // true from open until the close animation has fully finished
    private ContextMenu? _activeContextMenu;
    private IntPtr _mouseHookId = IntPtr.Zero;
    private NativeMethods.LowLevelMouseProc? _mouseHookProc;
    private bool _suppressDrawerOpenOnThisClick;

    private PetState _state = PetState.Walk;
    private bool _facingLeft;
    private int _frameIndex;
    private int _ticksInCurrentState;
    private int _nextStateChangeTicks = 90;
    private int _eatTicksRemaining;
    private int _fullscreenCheckCounter;
    private bool _userPaused;
    private double _userYOffset;

    private double _minX = 40;
    private double _maxX = 1200;
    private double _baselineBottomY = 1030;
    private double _walkSpeed = 1.5;

    // Manual drag / move & gravity physics state
    private bool _isPointerDownOnPet;
    private bool _isManualDraggingPet;
    private Point _pointerDownScreenDip;
    private double _windowStartLeft;
    private double _windowStartTop;
    private double _verticalVelocity;
    private const double GravityAcceleration = 2.6;
    private const double MaxFallSpeed = 28.0;

    private readonly Timers.TimerService? _timer;
    private Timers.TimerChipWindow? _timerChip;

    public PetWindow(SessionManager session, BasketStore store, IngestService ingest, Timers.TimerService? timer = null, bool timerSound = true)
    {
        _timer = timer;
        _session = session;
        _store = store;
        _ingest = ingest;

        Title = "Monstray Pet";
        Icon = Interop.PokeBallIconGenerator.CreateBitmapSource(scale: 2);
        Width = NormalWidth;
        Height = NormalHeight;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        AllowDrop = true;
        FontFamily = new FontFamily("Consolas, Courier New");

        var rootGrid = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)) // 1/255 alpha so full hitbox receives OLE DragEnter
        };

        // Expanded Catch visual frame (shown during DragEnter)
        _catchHitboxBorder = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            BorderThickness = new Thickness(2),
            Background = new SolidColorBrush(Color.FromArgb(55, 24, 24, 27)),
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(2)
        };
        rootGrid.Children.Add(_catchHitboxBorder);

        // Crisp NearestNeighbor pixel sprite (Shiny Gengar 84x72 canvas)
        _walkRotateTransform = new RotateTransform(0);
        _walkTranslateTransform = new TranslateTransform(0, 0);
        var spriteTransformGroup = new TransformGroup();
        spriteTransformGroup.Children.Add(_walkRotateTransform);
        spriteTransformGroup.Children.Add(_walkTranslateTransform);

        _spriteImage = new Image
        {
            Width = 84,
            Height = 72,
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 0),
            RenderTransformOrigin = new Point(0.5, 1.0),
            RenderTransform = spriteTransformGroup
        };
        RenderOptions.SetBitmapScalingMode(_spriteImage, BitmapScalingMode.NearestNeighbor);
        rootGrid.Children.Add(_spriteImage);

        // Item count badge (top-right of pet)
        // Same language as the tray: dark glass pill, hairline border, soft shadow, white semibold text.
        _countGlyph = new System.Windows.Shapes.Path
        {
            Fill = new SolidColorBrush(Color.FromRgb(245, 245, 247)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            SnapsToDevicePixels = false
        };
        // Semi-transparent glass, same tokens as the tray: translucent dark fill + hairline white border.
        _countBadge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 4, 4, 0),
            MinWidth = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(0xB8, 0x22, 0x22, 0x27)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x47, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new ScaleTransform(1, 1),
            Visibility = Visibility.Collapsed,
            Child = _countGlyph
        };
        RenderOptions.SetBitmapScalingMode(_countBadge, BitmapScalingMode.HighQuality);
        rootGrid.Children.Add(_countBadge);

        // Status banner (shows ✂ CUT or CATCH / NOM!)
        _statusText = new TextBlock
        {
            Text = "CATCH!",
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold,
            FontSize = 9,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _statusBanner = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
            Background = new SolidColorBrush(Color.FromRgb(24, 24, 27)),
            BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 1, 4, 1),
            Visibility = Visibility.Collapsed,
            Child = _statusText
        };
        rootGrid.Children.Add(_statusBanner);

        Content = rootGrid;

        // 20 FPS DispatcherTimer (50ms) matching Pokémon Black/White GIF 5cs frame timing
        _animTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(50)
        };
        _animTimer.Tick += OnAnimTimerTick;

        Loaded += OnLoaded;
        Closed += OnClosed;

        // The pet is clickable: show the standard Windows "link select" (hand) cursor over it,
        // SizeAll while it is being dragged.
        Cursor = Cursors.Hand;
        MouseLeftButtonDown += OnPetMouseLeftButtonDown;
        MouseMove += OnPetMouseMove;
        MouseLeftButtonUp += OnPetMouseLeftButtonUp;
        MouseRightButtonUp += OnPetMouseRightButtonUp;

        DragEnter += OnPetDragEnter;
        DragOver += OnPetDragOver;
        DragLeave += OnPetDragLeave;
        Drop += OnPetDrop;

        _store.Changed += OnStoreChanged;
        // The tray may already hold restored items before this window subscribes: draw the badge now.
        OnStoreChanged();

        if (_timer != null)
        {
            // Remaining time floats above Gengar while the tray is closed
            _timerChip = new Timers.TimerChipWindow(_timer, this, () => _isDrawerShown, () => _store.Items.Count, timerSound);
            Closed += (_, _) => _timerChip?.Close();
            // While a timer runs, the count moves into the timer pill: hide / show the badge when that flips
            bool wasActive = false;
            _timer.Changed += () => Dispatcher.InvokeAsync(() =>
            {
                if (_timer.IsActive == wasActive) return;
                wasActive = _timer.IsActive;
                UpdateBadgeVisibility(animate: true);
            });
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ApplyToolWindowStyles();
        // Explorer (re)creating the taskbar, e.g. right after sign-in when Monstray starts first, can leave the
        // pet out of the always-on-top band and with the wrong taskbar position: react to "TaskbarCreated".
        _hwnd = new WindowInteropHelper(this).Handle;
        _taskbarCreatedMsg = (int)NativeMethods.RegisterWindowMessage("TaskbarCreated");
        HwndSource.FromHwnd(_hwnd)?.AddHook(PetWndProc);
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayOrSessionChanged;
        Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
        // Event-driven (no polling): whenever another app comes to the front, make sure it didn't end up above
        // the pet. Costs nothing while the user stays in one app.
        _foregroundProc = OnForegroundChanged;
        _foregroundHook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _foregroundProc, 0, 0, NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS);
        RestoreDesktopPlacement("start");
        ScheduleStartupPins();
        RecalculateTaskbarWalkBounds();
        LoadUserSettings();

        // Start near right side of taskbar with user's configured Y-axis offset
        Left = Math.Max(_minX, _maxX - 180);
        Top = GetTargetFloorTop();

        // Start deterministic cycle: 1 Walk cycle (37 frames) -> 2 Idle cycles (84 frames) -> 1 Walk cycle
        _nextStateChangeTicks = PixelSpriteGenerator.WalkFrameCount;
        if (_userPaused)
        {
            SetState(PetState.Idle);
        }
        UpdateSpriteVisual();
        ApplyMotionSetting();   // "Low animation" from user_settings.json (loaded above)
        if (_petHidden) Visibility = Visibility.Hidden; else _animTimer.Start();

        _trayIcon = new TrayIconManager(
            this,
            onToggleDrawer: ToggleDrawer,
            onTogglePause: SetUserPaused,
            onClearAll: () => _store.ClearAllFromDrawer(),
            onQuit: () => Application.Current.Shutdown(),
            onShowContextMenu: ShowPetQuickMenu);

        _quickCatchGesture = new QuickCatchGestureService(
            _ingest,
            onQuickCatchTriggered: OnQuickCatchTriggered);

        InstallOutsideClickDismissHook();

        // Warm-up: build (never show) one tray a few seconds after start, so the very first open is as quick as
        // later ones. Without it .NET compiles the tray's code on that first click (~0.7 s of delay).
        var warm = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(4) };
        warm.Tick += (_, _) =>
        {
            warm.Stop();
            PrewarmDrawer();
            MemoryTrim.ScheduleTrim(TimeSpan.FromSeconds(8));   // start-up and the warm-up are done
        };
        warm.Start();
        // Start-up keeps settling for a while after that (sticky notes, the GC handing memory back): measured on the
        // live app, the early trim left ~22 MB while the real working set is ~12 MB. One more trim, once, later on.
        var settled = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(90) };
        settled.Tick += (_, _) =>
        {
            settled.Stop();
            if (!_isDrawerShown) MemoryTrim.TrimNow();
        };
        settled.Start();
    }

    private void InstallOutsideClickDismissHook()
    {
        _mouseHookProc = OnGlobalMouseHookCallback;
        _mouseHookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseHookProc, IntPtr.Zero, 0);
        if (_mouseHookId == IntPtr.Zero)
        {
            IntPtr hUser32 = NativeMethods.GetModuleHandle("user32.dll");
            _mouseHookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_MOUSE_LL, _mouseHookProc, hUser32, 0);
        }
    }

    private IntPtr OnGlobalMouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            if (msg is NativeMethods.WM_LBUTTONDOWN or NativeMethods.WM_RBUTTONDOWN or NativeMethods.WM_MBUTTONDOWN)
            {
                var hookStruct = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
                var clickScreenPt = new Point(hookStruct.pt.X, hookStruct.pt.Y);

                if ((_activeContextMenu != null && _activeContextMenu.IsOpen) ||
                    (_activeDrawer != null && _activeDrawer.IsLoaded))
                {
                    Dispatcher.InvokeAsync(() => HandleGlobalOutsideClick(clickScreenPt, msg));
                }
            }
        }
        return NativeMethods.CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private void HandleGlobalOutsideClick(Point clickScreenPt, int mouseMsg)
    {
        // 1. Close Right-Click ContextMenu if user clicked outside the menu panel
        if (_activeContextMenu != null && _activeContextMenu.IsOpen)
        {
            try
            {
                if (_activeContextMenu.ActualWidth > 0 && _activeContextMenu.ActualHeight > 0 &&
                    PresentationSource.FromVisual(_activeContextMenu) != null)
                {
                    Point topLeft = _activeContextMenu.PointToScreen(new Point(0, 0));
                    Point bottomRight = _activeContextMenu.PointToScreen(new Point(_activeContextMenu.ActualWidth, _activeContextMenu.ActualHeight));
                    var menuRect = new Rect(topLeft, bottomRight);
                    if (!menuRect.Contains(clickScreenPt))
                    {
                        _activeContextMenu.IsOpen = false;
                    }
                }
            }
            catch { }
        }

        // 2. Close DrawerWindow if user clicked outside the tray. Clicks on the pet are left to the pet's
        //    own handler, which toggles (or reverses) the tray without any time-based debounce.
        if (IsPointOnPet(clickScreenPt))
        {
            return;
        }
        if (_activeDrawer != null && _activeDrawer.IsLoaded &&
            !_activeDrawer.IsDraggingOut && !_activeDrawer.IsAreaSelecting)
        {
            try
            {
                if (_activeDrawer.ActualWidth > 0 && _activeDrawer.ActualHeight > 0 &&
                    PresentationSource.FromVisual(_activeDrawer) != null)
                {
                    // Only the visible tray counts as "inside"; the window also has transparent
                    // margins for the shadow and the genie funnel that clicks pass through.
                    // (the tray's Quick Look window counts as part of the tray)
                    var drawerRect = _activeDrawer.GetTrayScreenRectPx();
                    if (!drawerRect.IsEmpty && !_activeDrawer.ContainsScreenPointPx(clickScreenPt))
                    {
                        BeginCloseDrawer();
                    }
                }
            }
            catch { }
        }
    }

    public bool IsUserPaused => _userPaused;
    public double UserYOffset => _userYOffset;

    private double GetTargetFloorTop() => _baselineBottomY - Height + _userYOffset;

    public void SetUserYOffset(double offsetPx, bool persist = true)
    {
        _userYOffset = Math.Clamp(Math.Round(offsetPx, 1), -400.0, 200.0);
        Top = GetTargetFloorTop();
        _verticalVelocity = 0;
        if (persist)
        {
            SaveUserSettings();
        }
    }

    public void SetUserPaused(bool paused)
    {
        _userPaused = paused;
        if (paused && _state == PetState.Walk)
        {
            SetState(PetState.Idle);
        }
        else if (!paused && _state == PetState.Idle)
        {
            SetState(PetState.Walk);
        }
        _activeDrawer?.UpdateMoveToggleButtonVisual(_userPaused);
        SaveUserSettings();
    }

    private static string GetUserSettingsPath()
    {
        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Monstray");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, "user_settings.json");
    }

    private void LoadUserSettings()
    {
        try
        {
            string path = GetUserSettingsPath();
            if (!File.Exists(path)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.TryGetProperty("userYOffset", out var yProp) && yProp.TryGetDouble(out double yVal))
            {
                _userYOffset = Math.Clamp(yVal, -400.0, 200.0);
            }
            if (root.TryGetProperty("userPaused", out var pProp) && (pProp.ValueKind is JsonValueKind.True or JsonValueKind.False))
            {
                _userPaused = pProp.GetBoolean();
            }
            if (root.TryGetProperty("lowAnimation", out var lProp) && lProp.ValueKind == JsonValueKind.True)
            {
                Ui.Motion.Low = true;
            }
            if (root.TryGetProperty("petHidden", out var hProp) && hProp.ValueKind == JsonValueKind.True)
            {
                _petHidden = true;
            }
            if (root.TryGetProperty("gengarSkin", out var sProp) && Enum.TryParse(sProp.GetString(), true, out GengarSkin skin))
            {
                try { PixelSpriteGenerator.SetSkin(skin); } catch { }
            }
        }
        catch { }
    }

    private void SaveUserSettings()
    {
        try
        {
            string path = GetUserSettingsPath();
            string json = JsonSerializer.Serialize(new
            {
                userYOffset = _userYOffset,
                userPaused = _userPaused,
                gengarSkin = PixelSpriteGenerator.Skin.ToString(),
                lowAnimation = Ui.Motion.Low,
                petHidden = _petHidden
            });
            File.WriteAllText(path, json);
        }
        catch { }
    }

    public void OnQuickCatchTriggered(int addedCount, bool isCut)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_petHidden)
            {
                // No Gengar on screen: a burst of its own at the pointer instead of the pet's eat pose
                Ui.CatchBurstWindow.ShowAt(GetCursorDipPosition(), addedCount, isCut);
                return;
            }
            _eatTicksRemaining = 28; // ~1.4s happy eat pose (@ 50ms/tick)
            SetState(PetState.Eat);
            _statusBanner.Visibility = Visibility.Visible;
            _statusBanner.Background = isCut
                ? new SolidColorBrush(Color.FromRgb(220, 38, 38))
                : new SolidColorBrush(Color.FromRgb(22, 163, 74));
            _statusText.Text = isCut
                ? $"✂ X-CUT +{addedCount}!"
                : $"⚡ C-CATCH +{addedCount}!";
        });
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _animTimer.Stop();
        _store.Changed -= OnStoreChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayOrSessionChanged; // static events: unhook or leak
        Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
        if (_foregroundHook != IntPtr.Zero)
        {
            NativeMethods.UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
        if (_mouseHookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }
        _activeDrawer?.Close();
        _closingDrawer?.Close();
        _quickCatchGesture?.Dispose();
        _trayIcon?.Dispose();
    }

    private IntPtr _hwnd;
    private int _taskbarCreatedMsg;

    private IntPtr PetWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            Dispatcher.BeginInvoke(() => RestoreDesktopPlacement("taskbar created"), DispatcherPriority.Background);
        }
        return IntPtr.Zero;
    }

    private void OnDisplayOrSessionChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() => RestoreDesktopPlacement("display changed"), DispatcherPriority.Background);

    private void OnSessionSwitch(object? sender, Microsoft.Win32.SessionSwitchEventArgs e)
    {
        if (e.Reason is Microsoft.Win32.SessionSwitchReason.SessionUnlock or Microsoft.Win32.SessionSwitchReason.SessionLogon or Microsoft.Win32.SessionSwitchReason.ConsoleConnect)
        {
            Dispatcher.BeginInvoke(() => RestoreDesktopPlacement("session " + e.Reason), DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// Started with Windows, Monstray is often up before Explorer and the other startup apps have finished
    /// creating their windows, and one of them can push the pet out of the always-on-top band. So only in the
    /// first minutes after Windows starts, re-pin a few times while the desktop settles (3 s … 2 min after
    /// launch), then never again; later changes are caught by the TaskbarCreated / display / unlock events.
    /// </summary>
    private void ScheduleStartupPins()
    {
        if (Environment.TickCount64 > TimeSpan.FromMinutes(10).TotalMilliseconds) return; // not a fresh sign-in
        int[] afterSeconds = { 3, 10, 30, 60, 120 };
        int next = 0;
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(afterSeconds[0]) };
        timer.Tick += (_, _) =>
        {
            RestoreDesktopPlacement("startup check " + afterSeconds[next] + " s");
            if (++next >= afterSeconds.Length) { timer.Stop(); return; }
            timer.Interval = TimeSpan.FromSeconds(afterSeconds[next] - afterSeconds[next - 1]);
        };
        timer.Start();
    }

    private IntPtr _foregroundHook;
    private NativeMethods.WinEventProc? _foregroundProc; // kept referenced so the GC doesn't collect the callback

    private void OnForegroundChanged(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        Notes.StickyNotes.EnsureTopmost();
        if (!IsLoaded || Visibility != Visibility.Visible) return;
        if (NativeMethods.EnsureTopmost(_hwnd)) LogZOrder("re-pinned on top: an app window was above the pet");
    }

    /// <summary>Back on top of other apps, and back on the (possibly moved) taskbar.</summary>
    private void RestoreDesktopPlacement(string reason)
    {
        if (!IsLoaded) return;
        // Only touches the z-order when the pet really fell out of the always-on-top band: re-ordering it inside
        // the band would fight other always-on-top windows (e.g. Grammarly's overlay) and flicker.
        bool fixedTop = NativeMethods.EnsureTopmost(_hwnd);
        // New taskbar edge only; the existing gravity glides the pet there (no jump in Top).
        RecalculateTaskbarWalkBounds();
        LogZOrder(fixedTop ? $"re-pinned on top after {reason}" : $"checked after {reason}: still on top");
    }

    /// <summary>Diagnostics for the "pet behind other windows after sign-in" case: %LOCALAPPDATA%\Monstray\zorder.log</summary>
    private static void LogZOrder(string message)
    {
        try
        {
            string path = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Monstray", "zorder.log");
            var info = new System.IO.FileInfo(path);
            if (info.Exists && info.Length > 64 * 1024) info.Delete();
            System.IO.File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message} (Windows up {TimeSpan.FromMilliseconds(Environment.TickCount64).TotalMinutes:0.0} min){Environment.NewLine}");
        }
        catch { }
    }

    private void PrewarmDrawer()
    {
        if (_activeDrawer != null || _closingDrawer != null) return;
        try
        {
            var w = new DrawerWindow(_store, new Rect(-20000, -20000, Width, Height), () => _userPaused, _ => { }, null, null, _timer);
            new WindowInteropHelper(w).EnsureHandle();
            if (w.Content is FrameworkElement root)
            {
                root.Measure(new Size(w.Width, w.Height));
                root.Arrange(new Rect(0, 0, w.Width, w.Height));
                root.UpdateLayout();
            }
            w.Close();
        }
        catch { }
    }

    private void ApplyToolWindowStyles()
    {
        var helper = new WindowInteropHelper(this);
        IntPtr hwnd = helper.EnsureHandle();
        long exStyle = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
    }

    public void RecalculateTaskbarWalkBounds()
    {
        // Primary approach: SystemParameters.WorkArea gives exact usable desktop area above taskbar in WPF DIPs
        var workArea = SystemParameters.WorkArea;

        // Also query SHAppBarMessage(ABM_GETTASKBARPOS) to verify taskbar edge
        var abd = new NativeMethods.APPBARDATA
        {
            cbSize = Marshal.SizeOf<NativeMethods.APPBARDATA>()
        };
        IntPtr res = NativeMethods.SHAppBarMessage(NativeMethods.ABM_GETTASKBARPOS, ref abd);

        double dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (dpiScale <= 0) dpiScale = 1.0;

        _minX = workArea.Left + 24;
        _maxX = workArea.Right - Width - 24;
        _baselineBottomY = workArea.Bottom;

        if (res != IntPtr.Zero && abd.uEdge == 3) // ABE_BOTTOM = 3
        {
            double taskbarTopDip = abd.rc.top / dpiScale;
            if (taskbarTopDip > 100 && taskbarTopDip <= SystemParameters.PrimaryScreenHeight)
            {
                _baselineBottomY = taskbarTopDip;
            }
        }
    }

    private void OnAnimTimerTick(object? sender, EventArgs e)
    {
        // Low animation: Gengar is redrawn 10 times a second instead of 20, but the logic still advances two
        // steps per tick, so walking speed and animation timing stay the same (half the drawing work).
        AnimStep();
        if (Ui.Motion.Low) AnimStep();
        // Small, frequent gen0 GCs keep the idle footprint low (never while the tray is up: no GC in a genie frame)
        if (!_isDrawerShown) MemoryTrim.PaceGen0();
    }

    private void ApplyMotionSetting()
    {
        _animTimer.Interval = TimeSpan.FromMilliseconds(Ui.Motion.Low ? 100 : 50);
    }

    private void SetLowAnimation(bool on)
    {
        Ui.Motion.Low = on;
        ApplyMotionSetting();
        SaveUserSettings();
    }

    private void AnimStep()
    {
        // Check fullscreen every ~2 seconds (40 ticks @ 50ms)
        _fullscreenCheckCounter++;
        if (_fullscreenCheckCounter >= 40 && !_petHidden)
        {
            _fullscreenCheckCounter = 0;
            bool fullscreen = NativeMethods.IsFullscreenBusy(out string why);
            if (fullscreen && _state != PetState.Sleep && _state != PetState.Catch && _state != PetState.CatchCut)
            {
                SetState(PetState.Sleep);
                Visibility = Visibility.Hidden;
                LogZOrder("hidden: " + why);
                _timerChip?.Sync();
                Notes.StickyNotes.SetFullscreenHidden(true);
                return;
            }
            else if (!fullscreen && _state == PetState.Sleep)
            {
                LogZOrder("shown again");
                Visibility = Visibility.Visible;
                NativeMethods.EnsureTopmost(_hwnd);
                SetState(PetState.Idle);
                _timerChip?.Sync();
                Notes.StickyNotes.SetFullscreenHidden(false);
            }
        }

        if (_state == PetState.Sleep || _isManualDraggingPet)
        {
            return;
        }

        // Apply downward gravity whenever Gengar is above the taskbar baseline + user Y-axis offset (and not currently hovering in Catch mode)
        double targetFloorTop = GetTargetFloorTop();
        if (_state is not (PetState.Catch or PetState.CatchCut) && Top < targetFloorTop - 0.5)
        {
            _verticalVelocity = Math.Min(MaxFallSpeed, _verticalVelocity + GravityAcceleration);
            double nextTop = Top + _verticalVelocity;
            if (nextTop >= targetFloorTop)
            {
                Top = targetFloorTop;
                _verticalVelocity = 0;
            }
            else
            {
                Top = nextTop;
            }
        }
        else if (_state is not (PetState.Catch or PetState.CatchCut))
        {
            Top = targetFloorTop;
            _verticalVelocity = 0;
        }

        int frameCount = PixelSpriteGenerator.GetFrameCountForState(_state);

        if (_state == PetState.Eat)
        {
            _frameIndex = (_frameIndex + 1) % frameCount;
            UpdateSpriteVisual();

            _eatTicksRemaining--;
            if (_eatTicksRemaining <= 0)
            {
                SetState(PetState.Idle);
            }
            return;
        }

        if (_state == PetState.Catch || _state == PetState.CatchCut)
        {
            // Stay anchored in place while user hovers with file, but keep Shiny Gengar's back sprite animated!
            _frameIndex = (_frameIndex + 1) % frameCount;
            UpdateSpriteVisual();
            return;
        }

        // Stay put in Idle while paused, or while the tray is open (it is anchored to the pet).
        if (_userPaused || _isDrawerShown)
        {
            if (_state != PetState.Idle) SetState(PetState.Idle);
            _frameIndex = (_frameIndex + 1) % frameCount;
            UpdateSpriteVisual();
            return;
        }

        _ticksInCurrentState++;
        if (_ticksInCurrentState >= _nextStateChangeTicks)
        {
            _ticksInCurrentState = 0;
            if (_state == PetState.Walk)
            {
                // Walk 1x finished -> transition seamlessly to Idle 2x (2 * 42 = 84 ticks)
                SetState(PetState.Idle);
                _nextStateChangeTicks = PixelSpriteGenerator.IdleFrameCount * 2;
                return;
            }
            else
            {
                // Idle 2x finished -> transition to Walk 1x (1 * 37 = 37 ticks)
                if (_rng.NextDouble() < 0.35)
                {
                    _facingLeft = !_facingLeft;
                }
                SetState(PetState.Walk);
                _nextStateChangeTicks = PixelSpriteGenerator.WalkFrameCount;
                return;
            }
        }

        if (_state == PetState.Walk)
        {
            double dir = _facingLeft ? -1.0 : 1.0;
            double nextLeft = Left + (dir * _walkSpeed);
            if (nextLeft <= _minX)
            {
                nextLeft = _minX;
                _facingLeft = false;
            }
            else if (nextLeft >= _maxX)
            {
                nextLeft = _maxX;
                _facingLeft = true;
            }

            Left = nextLeft;
        }

        _frameIndex = (_frameIndex + 1) % PixelSpriteGenerator.GetFrameCountForState(_state);
        UpdateSpriteVisual();
    }

    private void SetState(PetState newState)
    {
        if (_state == newState) return;

        bool wasCatch = _state is PetState.Catch or PetState.CatchCut;
        bool isNowCatch = newState is PetState.Catch or PetState.CatchCut;

        _state = newState;
        _frameIndex = 0; // Always start at frame 0 of the target state's sequence (#42 for Walk, #00 for Idle)

        if (!wasCatch && isNowCatch)
        {
            // Expand hitbox centered horizontally, anchored to current bottom line
            double centerX = Left + (Width / 2.0);
            double bottomY = Top + Height;
            Width = CatchWidth;
            Height = CatchHeight;
            Left = centerX - (Width / 2.0);
            Top = bottomY - Height;
        }
        else if (wasCatch && !isNowCatch)
        {
            double centerX = Left + (Width / 2.0);
            double bottomY = Top + Height;
            Width = NormalWidth;
            Height = NormalHeight;
            Left = Math.Max(_minX, Math.Min(centerX - (Width / 2.0), _maxX));
            Top = Math.Min(bottomY - Height, GetTargetFloorTop());
        }

        UpdateCatchOverlayVisual();
        UpdateSpriteVisual();
    }

    private void UpdateCatchOverlayVisual()
    {
        if (_state == PetState.CatchCut)
        {
            _catchHitboxBorder.Visibility = Visibility.Visible;
            _catchHitboxBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
            _statusBanner.Visibility = Visibility.Visible;
            _statusBanner.Background = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            _statusText.Text = "✂ SHIFT: CUT";
        }
        else if (_state == PetState.Catch)
        {
            _catchHitboxBorder.Visibility = Visibility.Visible;
            _catchHitboxBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(56, 189, 248));
            _statusBanner.Visibility = Visibility.Visible;
            _statusBanner.Background = new SolidColorBrush(Color.FromRgb(2, 132, 199));
            _statusText.Text = "+ DROP COPY";
        }
        else if (_state == PetState.Eat)
        {
            _catchHitboxBorder.Visibility = Visibility.Collapsed;
            _statusBanner.Visibility = Visibility.Visible;
            _statusBanner.Background = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            _statusText.Text = "NOM! GOT IT!";
        }
        else
        {
            _catchHitboxBorder.Visibility = Visibility.Collapsed;
            _statusBanner.Visibility = Visibility.Collapsed;
        }
    }

    private void UpdateSpriteVisual()
    {
        _spriteImage.Source = PixelSpriteGenerator.CreateSprite(_state, _frameIndex, _facingLeft);
        if (_walkRotateTransform.Angle != 0.0) _walkRotateTransform.Angle = 0.0;
        if (_walkTranslateTransform.Y != 0.0) _walkTranslateTransform.Y = 0.0;
    }

    /// <summary>Badge is visible only when there are items AND the tray is closed.</summary>
    private void UpdateBadgeVisibility(bool animate)
    {
        // a running timer shows the count inside its pill above the pet instead
        bool show = _store.Items.Count > 0 && !_isDrawerShown && !(_timer?.IsActive ?? false);
        bool isShown = _countBadge.Visibility == Visibility.Visible && _countBadge.Opacity > 0.01;
        if (!animate)
        {
            _countBadge.BeginAnimation(OpacityProperty, null);
            _countBadge.Opacity = 1;
            _countBadge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (show == isShown) return;

        var dur = TimeSpan.FromMilliseconds(show ? 200 : 120);
        var fade = new System.Windows.Media.Animation.DoubleAnimation(show ? 0 : 1, show ? 1 : 0, dur);
        if (show)
        {
            _countBadge.Visibility = Visibility.Visible;
        }
        else
        {
            fade.Completed += (_, _) =>
            {
                if (_isDrawerShown || _store.Items.Count == 0) _countBadge.Visibility = Visibility.Collapsed;
            };
        }
        _countBadge.BeginAnimation(OpacityProperty, fade);
        if (_countBadge.RenderTransform is ScaleTransform sc)
        {
            var scale = new System.Windows.Media.Animation.DoubleAnimation(show ? 0.6 : 1, show ? 1 : 0.6, dur)
            {
                EasingFunction = show
                    ? new System.Windows.Media.Animation.BackEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut, Amplitude = 0.5 }
                    : null
            };
            sc.BeginAnimation(ScaleTransform.ScaleXProperty, scale);
            sc.BeginAnimation(ScaleTransform.ScaleYProperty, scale);
        }
    }

    private void SetBadgeText(string text)
    {
        double ppd = 1.0;
        try { ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch { }
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
            11, Brushes.White, ppd);
        var geo = ft.BuildGeometry(new Point(0, 0));
        var b = geo.Bounds;
        if (!b.IsEmpty)
        {
            // Move the ink box to the origin; the Path is then centred by layout on its real glyph bounds.
            geo.Transform = new TranslateTransform(-b.X, -b.Y);
        }
        geo.Freeze();
        _countGlyph.Data = geo;
        // One digit: perfect circle. More: pill with side padding.
        _countBadge.Padding = text.Length > 1 ? new Thickness(6, 0, 6, 0) : new Thickness(0);
    }

    private void OnStoreChanged()
    {
        Dispatcher.InvokeAsync(() =>
        {
            int count = _store.Items.Count;
            bool grew = count > _lastBadgeCount;
            _lastBadgeCount = count;
            SetBadgeText(count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture));
            UpdateBadgeVisibility(animate: false);
            if (grew && _countBadge.RenderTransform is ScaleTransform pop)
            {
                // Small "pop" when something new lands in the tray
                var anim = new System.Windows.Media.Animation.DoubleAnimation(1.4, 1, TimeSpan.FromMilliseconds(420))
                {
                    EasingFunction = new System.Windows.Media.Animation.ElasticEase { Oscillations = 1, Springiness = 4 }
                };
                pop.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
                pop.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
            }
            _trayIcon?.UpdateTooltip(count);
            _timerChip?.Sync();
        });
    }

    private void OnPetDragEnter(object sender, DragEventArgs e)
    {
        UpdateCatchStateFromDragEvent(e);
        e.Handled = true;
    }

    private void OnPetDragOver(object sender, DragEventArgs e)
    {
        UpdateCatchStateFromDragEvent(e);
        e.Handled = true;
    }

    private void OnPetDragLeave(object sender, DragEventArgs e)
    {
        SetState(PetState.Idle);
        e.Handled = true;
    }

    private async void OnPetDrop(object sender, DragEventArgs e)
    {
        try
        {
            bool shiftPressed = e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey);
            int added = await _ingest.IngestDropAsync(e.Data, shiftPressed);
            if (added > 0)
            {
                _eatTicksRemaining = 24; // ~1.2s happy eat pose (@ 50ms/tick)
                SetState(PetState.Eat);
            }
            else
            {
                SetState(PetState.Idle);
            }
        }
        catch
        {
            SetState(PetState.Idle);
        }
        finally
        {
            e.Handled = true;
        }
    }

    private void UpdateCatchStateFromDragEvent(DragEventArgs e)
    {
        bool shiftPressed = e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey);
        bool canCut = _ingest.CanCutFromDataObject(e.Data, shiftPressed);

        if (canCut)
        {
            e.Effects = DragDropEffects.Move | DragDropEffects.Copy;
            SetState(PetState.CatchCut);
        }
        else
        {
            e.Effects = DragDropEffects.Copy;
            SetState(PetState.Catch);
        }
    }

    private Point GetCursorDipPosition()
    {
        NativeMethods.GetCursorPos(out var pt);
        double dpiX = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double dpiY = VisualTreeHelper.GetDpi(this).DpiScaleY;
        if (dpiX <= 0) dpiX = 1.0;
        if (dpiY <= 0) dpiY = 1.0;
        return new Point(pt.X / dpiX, pt.Y / dpiY);
    }

    private void OnPetMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _suppressDrawerOpenOnThisClick = false;

        // If right-click menu is open, clicking Gengar closes the right-click menu
        if (_activeContextMenu != null && _activeContextMenu.IsOpen)
        {
            _activeContextMenu.IsOpen = false;
            _suppressDrawerOpenOnThisClick = true;
        }

        // Tray open -> this click closes it (genie back into the pet).
        // Tray still closing -> this click reverses it straight back out. No waiting, no debounce.
        if (_activeDrawer != null && _activeDrawer.IsLoaded)
        {
            BeginCloseDrawer();
            _suppressDrawerOpenOnThisClick = true;
        }
        else if (TryReopenClosingDrawer())
        {
            _suppressDrawerOpenOnThisClick = true;
        }

        _isPointerDownOnPet = true;
        _isManualDraggingPet = false;
        _pointerDownScreenDip = GetCursorDipPosition();
        _windowStartLeft = Left;
        _windowStartTop = Top;
        CaptureMouse();
        e.Handled = true;
    }

    private void OnPetMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPointerDownOnPet || e.LeftButton != MouseButtonState.Pressed)
            return;

        Point currentScreenDip = GetCursorDipPosition();
        Vector delta = currentScreenDip - _pointerDownScreenDip;

        if (!_isManualDraggingPet &&
            (Math.Abs(delta.X) >= 5.0 || Math.Abs(delta.Y) >= 5.0))
        {
            _isManualDraggingPet = true;
            Cursor = Cursors.SizeAll;
        }

        if (_isManualDraggingPet)
        {
            var workArea = SystemParameters.WorkArea;
            double newLeft = _windowStartLeft + delta.X;
            double newTop = _windowStartTop + delta.Y;

            // Clamp within primary screen bounds while being dragged; gravity will pull Gengar back down upon release!
            newLeft = Math.Max(workArea.Left, Math.Min(newLeft, workArea.Right - Width));
            double maxBottomTop = Math.Max(GetTargetFloorTop(), SystemParameters.PrimaryScreenHeight - Height);
            newTop = Math.Max(workArea.Top, Math.Min(newTop, maxBottomTop));

            Left = newLeft;
            Top = newTop;
            _verticalVelocity = 0;
        }
    }

    private void OnPetMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        bool wasDragging = _isManualDraggingPet;
        _isPointerDownOnPet = false;
        _isManualDraggingPet = false;
        _verticalVelocity = 0; // Gravity starts accelerating downward smoothly on next tick!
        Cursor = Cursors.Hand;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }

        if (!wasDragging)
        {
            if (_suppressDrawerOpenOnThisClick)
            {
                _suppressDrawerOpenOnThisClick = false;
            }
            else
            {
                ToggleDrawer();
            }
        }
        e.Handled = true;
    }

    private void OnPetMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowPetQuickMenu();
        e.Handled = true;
    }

    public void ShowPetQuickMenu()
    {
        if (_activeContextMenu != null && _activeContextMenu.IsOpen)
        {
            _activeContextMenu.IsOpen = false;
        }

        var menu = Ui.MenuTheme.CreateMenu();
        _activeContextMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeContextMenu, menu))
            {
                _activeContextMenu = null;
            }
        };

        // Dark glass menu matching the tray. The Y-axis editor moved into its own popover.
        bool drawerOpen = _activeDrawer != null && _activeDrawer.IsLoaded;
        menu.Items.Add(Ui.MenuTheme.Item(Ui.MenuTheme.GlyphTray, drawerOpen ? "Close tray" : "Open tray",
            _store.Items.Count == 1 ? "1 item" : $"{_store.Items.Count} items", ToggleDrawer));
        if (!_petHidden)
        {
            menu.Items.Add(Ui.MenuTheme.Item(_userPaused ? Ui.MenuTheme.GlyphPlay : Ui.MenuTheme.GlyphPause,
                _userPaused ? "Resume pet" : "Pause pet", null, () => SetUserPaused(!_userPaused)));
        }
        menu.Items.Add(new Separator());
        // Hidden: the tray opens at the mouse pointer (tray icon, Alt+Q). This menu stays reachable from the tray icon.
        menu.Items.Add(Ui.MenuTheme.Item(_petHidden ? "\uE890" : "\uED1A", _petHidden ? "Show Gengar" : "Hide Gengar", null,
            () => SetPetHidden(!_petHidden)));
        if (!_petHidden)
        {
            var nextSkin = PixelSpriteGenerator.Skin == GengarSkin.Shiny ? GengarSkin.Classic : GengarSkin.Shiny;
            menu.Items.Add(Ui.MenuTheme.Item("\uE790", "Gengar color", PixelSpriteGenerator.Skin.ToString(), () => SetSkin(nextSkin)));
            menu.Items.Add(Ui.MenuTheme.Item(Ui.MenuTheme.GlyphPosition, "Pet position…", null,
                () => Dispatcher.BeginInvoke(ShowPositionPopover, DispatcherPriority.Background)));
        }
        menu.Items.Add(Ui.MenuTheme.Toggle("\uE916", "Low animation", Ui.Motion.Low, SetLowAnimation));
        menu.Items.Add(Ui.MenuTheme.Toggle(Ui.MenuTheme.GlyphPower, "Start with Windows",
            StartupManager.IsAutoStartEnabled(), on => StartupManager.SetAutoStart(on)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Ui.MenuTheme.Item(Ui.MenuTheme.GlyphExit, "Quit", null, () => Application.Current.Shutdown()));

        menu.IsOpen = true;
    }

    private bool _petHidden;
    public bool IsPetHidden => _petHidden;

    /// <summary>
    /// "Hide Gengar": for people who don't want a pet on the taskbar. The pet window and its animation stop
    /// (no drawing at all), the time/count pill goes with it, and the tray opens at the mouse pointer instead.
    /// </summary>
    public void SetPetHidden(bool hidden)
    {
        if (_petHidden == hidden) return;
        _petHidden = hidden;
        SaveUserSettings();
        _positionPopover?.AnimateClose();
        if (hidden)
        {
            _animTimer.Stop();
            Visibility = Visibility.Hidden;
            MemoryTrim.ScheduleTrim(TimeSpan.FromSeconds(2));   // nothing animates any more
        }
        else
        {
            if (_state == PetState.Sleep) SetState(PetState.Idle);
            Visibility = Visibility.Visible;
            NativeMethods.EnsureTopmost(_hwnd);
            _animTimer.Start();
            if (!Ui.Motion.Reduced)
            {
                _spriteImage.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));
            }
        }
        _timerChip?.Sync();
    }

    /// <summary>Swaps Gengar's colours with a quick fade, keeps the pose, and remembers the choice.</summary>
    private void SetSkin(GengarSkin skin)
    {
        try { PixelSpriteGenerator.SetSkin(skin); }
        catch { return; } // keep the current colours if the other GIF pair cannot be read
        UpdateSpriteVisual();
        SaveUserSettings();
        if (!Ui.Motion.Reduced)
        {
            _spriteImage.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(260)));
        }
    }

    private Ui.PositionPopover? _positionPopover;

    public void ShowPositionPopover()
    {
        _positionPopover?.AnimateClose();
        var petRect = new Rect(Left, Top, Width, Height);
        var popover = new Ui.PositionPopover(
            petRect,
            () => _userYOffset,
            offset => SetUserYOffset(offset),
            () =>
            {
                RecalculateTaskbarWalkBounds();
                SetUserYOffset(0.0);
            });
        popover.Closed += (_, _) =>
        {
            if (ReferenceEquals(_positionPopover, popover)) _positionPopover = null;
        };
        _positionPopover = popover;
        popover.Show();
        popover.Activate();
    }

    /// <summary>Opens the tray (or brings it back) without ever closing it. Used when Monstray is launched again.</summary>
    public void ShowDrawer()
    {
        if (_activeDrawer != null && _activeDrawer.IsLoaded)
        {
            _activeDrawer.Activate();
            return;
        }
        if (TryReopenClosingDrawer()) return;
        ToggleDrawer();
    }

    /// <summary>
    /// Keyboard shortcut (Alt+Q by default): open the tray under the mouse pointer, or close it when it is
    /// already open. A tray that is still closing comes straight back.
    /// </summary>
    public void ToggleDrawerAtCursor()
    {
        if (_activeDrawer != null && _activeDrawer.IsLoaded)
        {
            BeginCloseDrawer();
            return;
        }
        if (TryReopenClosingDrawer()) return;
        OpenDrawer(GetCursorDipPosition());
    }

    public void ToggleDrawer()
    {
        if (_activeDrawer != null && _activeDrawer.IsLoaded)
        {
            BeginCloseDrawer();
            return;
        }
        if (TryReopenClosingDrawer())
        {
            return;
        }

        OpenDrawer(null);
    }

    private void OpenDrawer(Point? cursorAnchor)
    {
        // Gengar hidden: every tray (tray icon, Alt+Q, second launch) opens at the pointer, genie from the pointer.
        if (_petHidden) cursorAnchor ??= GetCursorDipPosition();
        var petRect = _petHidden ? Rect.Empty : new Rect(Left, Top, Width, Height);
        _activeDrawer = new DrawerWindow(_store, petRect, () => _userPaused, SetUserPaused,
            (data, shift) => _ingest.IngestDropAsync(data, shift), cursorAnchor, _timer);
        _isDrawerShown = true;
        _timerChip?.Sync();
        UpdateBadgeVisibility(animate: true); // the tray shows the count itself
        if (_state == PetState.Walk) SetState(PetState.Idle);
        var drawer = _activeDrawer;
        drawer.Closed += (_, _) =>
        {
            if (ReferenceEquals(_closingDrawer, drawer)) _closingDrawer = null;
            if (ReferenceEquals(_activeDrawer, drawer)) _activeDrawer = null;
            _isDrawerShown = _activeDrawer != null || _closingDrawer != null;
            _timerChip?.Sync();
            UpdateBadgeVisibility(animate: true);
            // Thumbnails, Quick Look, converters: hand those pages back once the tray has been closed for a moment
            if (!_isDrawerShown) MemoryTrim.ScheduleTrim(TimeSpan.FromSeconds(3));
        };
        MemoryTrim.CancelTrim();
        drawer.Show();
        drawer.Activate();
    }

    private void BeginCloseDrawer()
    {
        var drawer = _activeDrawer;
        if (drawer == null) return;
        _activeDrawer = null;
        // A previous tray that is still closing finishes on its own; only one can be reversed.
        _closingDrawer = drawer;
        drawer.AnimateClose();
    }

    private bool TryReopenClosingDrawer()
    {
        var drawer = _closingDrawer;
        if (drawer == null || !drawer.IsLoaded || !drawer.IsClosing) return false;
        if (!drawer.TryReopen()) return false;
        _closingDrawer = null;
        _activeDrawer = drawer;
        _isDrawerShown = true;
        _timerChip?.Sync();
        UpdateBadgeVisibility(animate: true);
        return true;
    }

    private bool IsPointOnPet(Point screenPx)
    {
        if (!IsVisible) return false;
        try
        {
            if (PresentationSource.FromVisual(this) == null) return false;
            var tl = PointToScreen(new Point(0, 0));
            var br = PointToScreen(new Point(ActualWidth, ActualHeight));
            return new Rect(tl, br).Contains(screenPx);
        }
        catch
        {
            return false;
        }
    }
}
