using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Monstray.Basket;
using Monstray.Timers;
using Path = System.IO.Path;

namespace Monstray.Drawer;

/// <summary>
/// Monstray "Glass Dark" floating file shelf.
/// - 600 x 232 tray (plus a transparent margin for the soft shadow and the genie funnel).
/// - macOS-style genie open/close: the tray is snapshotted and cut into thin horizontal slices that
///   form a fixed sine-shaped funnel down to the pet. The content flows through the funnel, then the
///   funnel fans out to the full rectangle (technique after genie.js by Hakan Bilgin). All motion is
///   transform animation, composed on the render thread.
/// - Cards with filled image thumbnails, colour-coded type badges, width-based middle truncation,
///   hover lift, round ✕ that is only hit-testable while visible, enter/leave animations.
/// - Vertical list view, empty state, tray-as-drop-target, Undo toast after clearing.
/// - Figma-style marquee selection (selection count shown in the header).
/// </summary>
public sealed class DrawerWindow : Window
{
    // ---- Geometry -------------------------------------------------------------------------
    private const double TrayW = 600;
    private const double TrayH = 232;
    private const double ShadowPad = 24;   // transparent margin so the drop shadow is not clipped
    private const double PetGap = 8;       // space between tray and pet
    private const double PetAnchorInset = 24; // genie funnel ends this far inside the pet sprite
    private const double CardW = 98;
    private const double CardH = 126;
    private const double CardThumbH = 70;
    private const double CardGap = 12;
    private const double RowH = 38;

    // ---- Genie ------------------------------------------------------------------------------
    private const double GenieMouthW = 54; // funnel width where it enters the pet
    private double _genieMouthW = GenieMouthW; // narrower when the genie comes out of the pointer

    // ---- Palette ------------------------------------------------------------------------------
    private static readonly Brush TrayFill = B(0xF022_2227);
    private static readonly Brush TrayStroke = B(0x24FF_FFFF);
    private static readonly Brush TextBrush = B(0xFFF5_F5F7);
    private static readonly Brush TextMuted = B(0xFFA1_A1AA);
    private static readonly Brush Accent = B(0xFF0A_84FF);
    private static readonly Brush AccentRing = B(0x520A_84FF);
    private static readonly Brush AccentFill = B(0x290A_84FF);
    private static readonly Brush CardFill = B(0x0FFF_FFFF);
    private static readonly Brush CardFillHover = B(0x1AFF_FFFF);
    private static readonly Brush CardStroke = B(0x14FF_FFFF);
    private static readonly Brush RowFillHover = B(0x12FF_FFFF);
    private static readonly Brush RowFillSelected = B(0x330A_84FF);
    private static readonly Brush RowStrokeSelected = B(0xB30A_84FF);
    private static readonly Brush CutOrange = B(0xFFFF_9F0A);
    private static readonly Brush CutText = B(0xFFFF_B340);
    private static readonly Brush CutDash = B(0xBFFF_9F0A);
    private static readonly Brush MarqueeFill = B(0x2E0A_84FF);
    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly FontFamily UiFont = new("Segoe UI Variable Text, Segoe UI");

    private const string GlyphGrid = "";
    private const string GlyphList = "";
    private const string GlyphPause = "";
    private const string GlyphPlay = "";
    private const string GlyphDragOut = "";
    private const string GlyphTrash = "";
    private static readonly Geometry CloseCross = CreateCloseCross();

    private static Geometry CreateCloseCross()
    {
        var g = Geometry.Parse("M0,0 L7,7 M7,0 L0,7");
        g.Freeze();
        return g;
    }
    private const string GlyphCut = "";
    private const string GlyphDrop = "";
    private const string GlyphSort = "";

    private static readonly HashSet<string> FillThumbExts = new(StringComparer.OrdinalIgnoreCase)
    {
        "png", "jpg", "jpeg", "gif", "bmp", "webp", "tif", "tiff", "ico", "heic",
        "mp4", "mov", "avi", "mkv", "webm", "wmv", "m4v"
    };

    private readonly BasketStore _store;
    private readonly Func<bool> _getIsPaused;
    private readonly Action<bool> _setIsPaused;
    private readonly Func<IDataObject, bool, Task<int>>? _ingestDrop;
    private readonly ResourceDictionary _styles;

    // Layout (window coordinates)
    private bool _trayAbove = true;
    private double _trayTopWin;
    private double _regionTop;
    private double _regionH;
    private double _petDx;
    private double _trayLeftWin = ShadowPad; // tray x inside the window (wider window when the pet is off to the side)

    private readonly Canvas _windowCanvas;
    private readonly Grid _trayHost;
    private readonly Border _rootBorder;
    private readonly Border _dropGlow;
    private readonly Grid _shadowHost;
    private readonly Canvas _genieLayer;
    private bool _isClosingAnimated;
    private bool _genieRunning;

    private readonly ListBox _listBox;
    private readonly Canvas _overlayCanvas;
    private readonly Border _marqueeBorder;
    private readonly TextBlock _headerCountText;
    private readonly Border _selectionChip;
    private readonly TextBlock _selectionChipText;
    private readonly Grid _emptyPanel;
    private readonly Grid _dropOverlay;
    private readonly Border _toast;
    private readonly TextBlock _toastText;
    private readonly ScaleTransform _toastProgress;
    private readonly TranslateTransform _toastShift;
    private readonly Button _toggleMoveBtn;
    private readonly ToggleButton _gridBtn;
    private readonly ToggleButton _listBtn;
    private readonly Button _dragAllBtn;
    private readonly Button _clearBtn;

    private bool _isListView;

    // Files | Timer tabs (the Timer tab only exists when a TimerService is supplied)
    private readonly TimerService? _timer;
    private TimerView? _timerView;   // built the first time the Timer tab is shown
    private Grid? _contentGrid;
    private Button? _filesTabBtn, _timerTabBtn, _notesTabBtn, _closeBtnRef;
    private Ellipse? _timerDot;
    private StackPanel? _toolsPanel;
    private string _tab = "files";                // "files" | "timer" | "notes"
    private Notes.NotesView? _notesView;          // built the first time the Notes tab is shown
    private bool FilesTab => _tab == "files";
    private Preview.QuickLookWindow? _quickLook;

    public enum SortMode { Recent, Name, Size, Type }
    private static SortMode _sortMode = LoadSortMode();
    private Button _sortBtn = null!;
    private Point? _dragStartPoint;
    private bool _isDraggingOut;
    private bool _hasBuiltOnce;
    private HashSet<Guid> _knownIds = new();
    private readonly HashSet<Guid> _animateInIds = new();
    private readonly Dictionary<ListBoxItem, ItemVisual> _visuals = new();
    // Shared by every tray window of this process, so re-opening the tray costs no XAML parsing and no shell
    // thumbnail work (Windows Shell thumbnails are the slowest part of building the cards).
    internal static readonly Lazy<ResourceDictionary> SharedStyles = new(() => new ResourceDictionary
    {
        Source = new Uri("pack://application:,,,/Monstray;component/Drawer/DrawerStyles.xaml", UriKind.Absolute)
    });
    private static readonly Lazy<BitmapSource> SharedIcon = new(() => Interop.PokeBallIconGenerator.CreateBitmapSource(scale: 2));

    /// <summary>Thumbnails by size + path, invalidated when the file's size or modified time changes.</summary>
    private static readonly Dictionary<string, (long Stamp, BitmapSource? Image)> ThumbCache = new(StringComparer.OrdinalIgnoreCase);
    private const int ThumbCacheMax = 300;
    private List<(BasketItem Item, int Index)> _lastCleared = new();
    private DispatcherTimer? _toastTimer;

    // Area Selection (Marquee) state
    private bool _isAreaSelecting;
    private Point _areaSelectOrigin;
    private readonly HashSet<ListBoxItem> _initialSelectedBeforeMarquee = new();

    private sealed class ItemVisual
    {
        public BasketItem Item = null!;
        public ListBoxItem Container = null!;
        public FrameworkElement Root = null!;
        public Border Card = null!;
        public Border? Ring;
        public Button Delete = null!;
        public Button Pin = null!;
        public TranslateTransform Lift = null!;
        public ScaleTransform Scale = null!;
        public TranslateTransform Shift = null!;
        public bool IsRow;
        public bool IsHover;
        public bool IsLeaving;
    }

    public DrawerWindow(
        BasketStore store,
        Rect petScreenRect,
        Func<bool>? getIsPaused = null,
        Action<bool>? setIsPaused = null,
        Func<IDataObject, bool, Task<int>>? ingestDrop = null,
        Point? cursorAnchor = null,
        TimerService? timer = null)
    {
        _store = store;
        _timer = timer;
        _getIsPaused = getIsPaused ?? (() => false);
        _setIsPaused = setIsPaused ?? (_ => { });
        _ingestDrop = ingestDrop;

        _styles = SharedStyles.Value;   // parsed once per process, not on every open
        Resources.MergedDictionaries.Add(_styles);

        Title = "Monstray";
        Icon = SharedIcon.Value;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Topmost = true;
        ShowInTaskbar = false;
        Background = Brushes.Transparent;
        FontFamily = UiFont;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);

        if (cursorAnchor is Point cursor) PositionAtCursor(cursor, petScreenRect); else PositionWindow(petScreenRect);

        _windowCanvas = new Canvas { Width = Width, Height = Height };

        // ---- Tray host (shadow + glow + glass shell) ----------------------------------------
        _trayHost = new Grid { Width = TrayW, Height = TrayH };
        Canvas.SetLeft(_trayHost, _trayLeftWin);
        Canvas.SetTop(_trayHost, _trayTopWin);

        // Soft shadow, drawn ONLY outside the tray: the caster needs an opaque fill, so its inside is
        // clipped away. That keeps the glass exactly as translucent as the genie snapshot (no jump in
        // background when the genie hands over to the live tray). It lives outside _trayHost so it can
        // fade independently while the genie runs.
        var shadowCaster = new Border
        {
            Width = TrayW,
            Height = TrayH,
            Margin = new Thickness(ShadowPad),
            CornerRadius = new CornerRadius(10),
            Background = Brushes.Transparent   // no shadow around the tray (design choice: flat glass)
        };
        double shW = TrayW + ShadowPad * 2, shH = TrayH + ShadowPad * 2;
        _shadowHost = new Grid
        {
            Width = shW,
            Height = shH,
            IsHitTestVisible = false,
            Opacity = 0,
            Clip = new CombinedGeometry(
                GeometryCombineMode.Exclude,
                new RectangleGeometry(new Rect(0, 0, shW, shH)),
                new RectangleGeometry(new Rect(ShadowPad + 0.5, ShadowPad + 0.5, TrayW - 1, TrayH - 1), 9.5, 9.5)),
            Children = { shadowCaster },
            // The blur is rasterised once and reused while the opacity animates (software rendering would re-blur every frame)
            CacheMode = new BitmapCache()
        };
        Canvas.SetLeft(_shadowHost, 0);
        Canvas.SetLeft(_shadowHost, _trayLeftWin - ShadowPad);
        Canvas.SetTop(_shadowHost, _trayTopWin - ShadowPad);
        _dropGlow = new Border
        {
            Margin = new Thickness(-4),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(4),
            BorderBrush = B(0x400A_84FF),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _rootBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = TrayFill,
            BorderBrush = TrayStroke,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14),
            SnapsToDevicePixels = true
        };
        _trayHost.Children.Add(_dropGlow);
        _trayHost.Children.Add(_rootBorder);

        var mainGrid = new Grid();
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(10) });
        mainGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // ---- Header ---------------------------------------------------------------------------
        var topBarGrid = new Grid();
        topBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftHeader = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftHeader.Children.Add(new TextBlock
        {
            Text = "Monstray",
            Foreground = TextBrush,
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Center
        });
        _headerCountText = new TextBlock
        {
            Foreground = TextMuted,
            FontSize = 12,
            Margin = new Thickness(8, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        {
            // Files | Timer | Notes (Timer only when a TimerService is supplied)
            _filesTabBtn = Pill.Segment("Files");
            _filesTabBtn.Click += (_, _) => ShowTab("files", save: true);
            System.Windows.Automation.AutomationProperties.SetName(_filesTabBtn, "Files");
            var segments = new List<Button> { _filesTabBtn };
            if (_timer != null)
            {
                _timerTabBtn = Pill.Segment("Timer");
                _timerDot = new Ellipse { Width = 6, Height = 6, Fill = Pill.Green, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
                _timerTabBtn.Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children = { new TextBlock { Text = "Timer", VerticalAlignment = VerticalAlignment.Center }, _timerDot }
                };
                _timerTabBtn.Click += (_, _) => ShowTab("timer", save: true);
                System.Windows.Automation.AutomationProperties.SetName(_timerTabBtn, "Timer");
                segments.Add(_timerTabBtn);
            }
            _notesTabBtn = Pill.Segment("Notes");
            _notesTabBtn.Click += (_, _) => ShowTab("notes", save: true);
            System.Windows.Automation.AutomationProperties.SetName(_notesTabBtn, "Notes");
            segments.Add(_notesTabBtn);
            var tabBar = Pill.Bar(segments);
            tabBar.Margin = new Thickness(12, 0, 0, 0);
            leftHeader.Children.Add(tabBar);
        }
        leftHeader.Children.Add(_headerCountText);

        _selectionChipText = new TextBlock
        {
            Foreground = B(0xFF8A_B8FF),
            FontWeight = FontWeights.SemiBold,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        };
        var chipCancel = new Button
        {
            Content = "Deselect",
            Style = (Style)_styles["PtTextButton"],
            Margin = new Thickness(4, 0, 0, 0),
        };
        Tip(chipCancel, "Clear selection");
        chipCancel.Click += (_, _) => _listBox!.UnselectAll();
        _selectionChip = new Border
        {
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = B(0x330A_84FF),
            Padding = new Thickness(10, 0, 3, 0),
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { _selectionChipText, chipCancel }
            }
        };
        leftHeader.Children.Add(_selectionChip);
        Grid.SetColumn(leftHeader, 0);
        topBarGrid.Children.Add(leftHeader);

        var tools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _toolsPanel = tools;

        // Segmented Grid / List
        _gridBtn = CreateSegButton(GlyphGrid, "Grid view");
        _listBtn = CreateSegButton(GlyphList, "List view");
        _gridBtn.IsChecked = true;
        _gridBtn.Click += (_, _) => SetListView(false);
        _listBtn.Click += (_, _) => SetListView(true);
        tools.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = B(0x12FF_FFFF),
            BorderBrush = B(0x14FF_FFFF),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(1),
            Margin = new Thickness(0, 0, 3, 0),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { _gridBtn, _listBtn } }
        });

        // Sort (pinned items always stay first)
        _sortBtn = CreateIconButton(GlyphSort, "Sort");
        _sortBtn.Click += (_, _) => ShowSortMenu();
        tools.Children.Add(_sortBtn);
        UpdateSortTooltip();

        // Pause / resume pet
        bool isPaused = _getIsPaused();
        _toggleMoveBtn = CreateIconButton(GlyphPause, "Pause pet");
        _toggleMoveBtn.Click += (_, _) =>
        {
            bool nextPaused = !_getIsPaused();
            _setIsPaused(nextPaused);
            UpdateMoveToggleButtonVisual(nextPaused);
        };
        UpdateMoveToggleButtonVisual(isPaused);
        tools.Children.Add(_toggleMoveBtn);

        tools.Children.Add(new Border
        {
            Width = 1,
            Height = 18,
            Margin = new Thickness(5, 0, 5, 0),
            Background = B(0x24FF_FFFF),
            VerticalAlignment = VerticalAlignment.Center
        });

        // Drag everything (or the selection) out
        _dragAllBtn = CreateIconButton(GlyphDragOut, "Hold and drag all files out");
        _dragAllBtn.PreviewMouseLeftButtonDown += (_, e) => _dragStartPoint = e.GetPosition(this);
        _dragAllBtn.PreviewMouseMove += OnDragAllPreviewMouseMove;
        tools.Children.Add(_dragAllBtn);

        // Clear (all, or the selection) with Undo
        _clearBtn = CreateIconButton(GlyphTrash, "Clear tray", danger: true);
        _clearBtn.Click += (_, _) => ClearWithUndo();
        tools.Children.Add(_clearBtn);

        // PokéBall = close button (genie back into the pet)
        var pokeballImg = new Image
        {
            Width = 22,
            Height = 22,
            Source = Interop.PokeBallIconGenerator.CreateBitmapSource(scale: 2)
        };
        RenderOptions.SetBitmapScalingMode(pokeballImg, BitmapScalingMode.HighQuality);
        var closeBtn = new Button
        {
            Content = pokeballImg,
            Style = (Style)_styles["PtPokeballButton"],
            Margin = new Thickness(6, 0, 0, 0),
        };
        _closeBtnRef = closeBtn;
        Tip(closeBtn, "Close tray");
        AutomationPropertiesHelper.SetName(closeBtn, "Close tray");
        closeBtn.Click += (_, _) => AnimateClose();
        tools.Children.Add(closeBtn);

        Grid.SetColumn(tools, 1);
        topBarGrid.Children.Add(tools);
        Grid.SetRow(topBarGrid, 0);
        mainGrid.Children.Add(topBarGrid);

        // ---- Content --------------------------------------------------------------------------
        var contentGrid = new Grid { ClipToBounds = false };
        _listBox = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            SelectionMode = SelectionMode.Extended,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            FocusVisualStyle = null,
            ItemContainerStyle = (Style)_styles["PtListItem"]
        };
        _listBox.SetValue(ScrollViewer.CanContentScrollProperty, false);
        ApplyListLayout();

        _listBox.PreviewMouseLeftButtonDown += OnListBoxPreviewMouseLeftButtonDown;
        _listBox.PreviewMouseMove += OnListBoxPreviewMouseMove;
        _listBox.PreviewMouseLeftButtonUp += OnListBoxPreviewMouseLeftButtonUp;
        _listBox.PreviewMouseWheel += OnListBoxPreviewMouseWheel;
        _listBox.SelectionChanged += (_, _) => UpdateSelectionVisuals();

        _overlayCanvas = new Canvas { IsHitTestVisible = false, ClipToBounds = true };
        _marqueeBorder = new Border
        {
            Background = MarqueeFill,
            BorderBrush = Accent,
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(3),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        _overlayCanvas.Children.Add(_marqueeBorder);

        _emptyPanel = CreateEmptyPanel();
        _dropOverlay = CreateDropOverlay();
        (_toast, _toastText, _toastProgress, _toastShift) = CreateToast();

        contentGrid.Children.Add(_listBox);
        contentGrid.Children.Add(_overlayCanvas);
        contentGrid.Children.Add(_emptyPanel);
        contentGrid.Children.Add(_dropOverlay);
        _contentGrid = contentGrid;
        contentGrid.Children.Add(_toast);
        Grid.SetRow(contentGrid, 2);
        mainGrid.Children.Add(contentGrid);

        _rootBorder.Child = mainGrid;
        _windowCanvas.Children.Add(_shadowHost);
        _windowCanvas.Children.Add(_trayHost);

        _genieLayer = new Canvas { Width = Width, Height = Height, IsHitTestVisible = false };
        _windowCanvas.Children.Add(_genieLayer);
        Content = _windowCanvas;

        // The tray itself is a drop target (not only the pet).
        AllowDrop = true;
        DragEnter += OnTrayDragEnter;
        DragOver += OnTrayDragOver;
        DragLeave += OnTrayDragLeave;
        Drop += OnTrayDrop;

        RebuildItems();

        if (_timer != null)
        {
            _timer.Changed += UpdateTimerDot;
            UpdateTimerDot();
        }
        ShowTab(LoadSetting("tab") ?? "files", save: false);

        _store.Changed += OnStoreChanged;
        Closed += (_, _) =>
        {
            if (_timer != null) _timer.Changed -= UpdateTimerDot;
            CompositionTarget.Rendering -= OnGenieFrame;
            _store.Changed -= OnStoreChanged;
            _toastTimer?.Stop();
        };
        KeyDown += OnDrawerKeyDown;
        // Tab (or Shift+Tab) flips between the Files and Timer tabs instead of moving keyboard focus.
        // Preview, so focus navigation never sees it first.
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Tab && !_genieRunning && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
            {
                // Files → Timer → Notes → Files (Shift+Tab goes back)
                var tabs = _timer != null ? new[] { "files", "timer", "notes" } : new[] { "files", "notes" };
                int i = Array.IndexOf(tabs, _tab);
                int step = (Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1;
                ShowTab(tabs[(i + step + tabs.Length) % tabs.Length], save: true);
                e.Handled = true;
            }
            else if (e.Key == Key.N && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.Control && !_genieRunning && !_isClosingAnimated)
            {
                // Ctrl+N: new note, Ctrl+Shift+N: new checklist
                ShowTab("notes", save: true);
                if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0) _notesView?.NewList(); else _notesView?.NewNote();
                e.Handled = true;
            }
            else if (e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control && _tab != "notes" && !_genieRunning && !_isClosingAnimated)
            {
                PasteFromClipboard();
                e.Handled = true;
            }
            else if (e.Key == Key.Space && FilesTab && !_genieRunning && Keyboard.Modifiers == ModifierKeys.None)
            {
                // Quick Look the selected item (Preview: the list box would otherwise use Space for selection)
                OpenQuickLook(null);
                e.Handled = true;
            }
        };
        Deactivated += (_, _) =>
        {
            // The Quick Look window is part of the tray: activating it must not close the tray
            if (!_isDraggingOut && !_isAreaSelecting && IsLoaded && !_isClosingAnimated && _quickLook == null)
            {
                AnimateClose();
            }
        };

        _trayHost.Opacity = 0;
        Loaded += (_, _) => RunGenieOpen();
    }

    public int SelectedItemCount => _listBox.SelectedItems.Count;
    public bool IsDraggingOut => _isDraggingOut;
    public bool IsAreaSelecting => _isAreaSelecting;

    /// <summary>
    /// Screen rectangle of the visible tray in DEVICE pixels (same space as low-level mouse hooks),
    /// excluding the transparent shadow and genie margins of the window.
    /// </summary>
    public Rect GetTrayScreenRectPx()
    {
        try
        {
            Point tl = _trayHost.PointToScreen(new Point(0, 0));
            Point br = _trayHost.PointToScreen(new Point(TrayW, TrayH));
            return new Rect(tl, br);
        }
        catch
        {
            return Rect.Empty;
        }
    }

    // =====================================================================================
    // Positioning
    // =====================================================================================

    private void PositionWindow(Rect petRect)
    {
        Rect work = GetWorkAreaForPoint(new Point(petRect.Left + petRect.Width / 2, petRect.Top + petRect.Height / 2));

        double petCx = petRect.Left + petRect.Width / 2.0;
        double trayLeft = petCx - TrayW / 2.0;
        trayLeft = Math.Max(work.Left + 8, Math.Min(trayLeft, work.Right - TrayW - 8));

        double trayTop = petRect.Top - TrayH - PetGap;
        _trayAbove = true;
        if (trayTop < work.Top + 8)
        {
            _trayAbove = false;
            trayTop = petRect.Bottom + PetGap;
            if (trayTop + TrayH > work.Bottom - 8)
            {
                trayTop = work.Bottom - TrayH - 8;
            }
        }

        double anchorY = _trayAbove ? petRect.Top + PetAnchorInset : petRect.Bottom - PetAnchorInset;
        ApplyLayout(trayLeft, trayTop, petCx, anchorY);
    }

    /// <summary>
    /// Opened with the keyboard shortcut: the tray appears just below the mouse pointer (or above it when
    /// there is no room), but the genie still comes out of Gengar and flies to the tray, so the tray
    /// always visibly belongs to the pet. Closing sends it back into Gengar.
    /// </summary>
    private void PositionAtCursor(Point cursor, Rect petRect)
    {
        Rect work = GetWorkAreaForPoint(cursor);
        var (trayLeft, trayTop, above) = ComputeCursorLayout(cursor, work);
        if (petRect.IsEmpty)
        {
            // Gengar is hidden ("Hide Gengar"): the tray simply comes out of the pointer, like the first version.
            _trayAbove = above;
            _genieMouthW = CursorMouthW;
            _followPointer = true;
            _followArea = work;
            ApplyLayout(trayLeft, trayTop, cursor.X, cursor.Y);
            return;
        }
        var (anchorX, anchorY, trayAbovePet) = ComputePetAnchor(petRect, trayTop);
        _trayAbove = trayAbovePet;
        ApplyLayout(trayLeft, trayTop, anchorX, anchorY);
    }

    /// <summary>Where the genie funnel ends on the pet, and whether the tray is above it.</summary>
    internal static (double X, double Y, bool TrayAbove) ComputePetAnchor(Rect petRect, double trayTop)
    {
        double petCx = petRect.Left + petRect.Width / 2.0;
        bool trayAbove = trayTop + TrayH / 2.0 <= petRect.Top + petRect.Height / 2.0;
        double y = trayAbove ? petRect.Top + PetAnchorInset : petRect.Bottom - PetAnchorInset;
        return (petCx, y, trayAbove);
    }

    private const double CursorGap = 14;     // space between the pointer and the tray
    private const double CursorMouthW = 26;  // genie funnel width at the pointer (Gengar hidden)
    private bool _followPointer;             // Gengar hidden: the genie goes where the pointer is, on open and close
    private Rect _followArea;                // ...so the window covers this whole work area (never moves on close)

    /// <summary>
    /// Gengar hidden: when the tray closes, the genie is sucked into wherever the mouse pointer is now (not
    /// where the tray was opened). The tray stays where it is on screen; only the window around it and the
    /// funnel end are re-laid out. A pointer over the tray itself (keyboard shortcut) keeps the old end.
    /// </summary>
    private void RetargetToPointer()
    {
        if (!_followPointer || !IsLoaded) return;
        try
        {
            Interop.NativeMethods.GetCursorPos(out var pt);
            var dpi = VisualTreeHelper.GetDpi(this);
            var c = new Point(pt.X / dpi.DpiScaleX, pt.Y / dpi.DpiScaleY);
            double trayLeft = Left + _trayLeftWin, trayTop = Top + _trayTopWin;
            var tray = new Rect(trayLeft, trayTop, TrayW, TrayH);
            if (tray.Contains(c)) return;

            // Pointer beside the tray: the funnel still has to leave through the top or bottom edge.
            // The window already covers the whole work area, so only the funnel end changes: no window move,
            // no resize, nothing that could flash a frame of the tray in the wrong place.
            bool above = c.Y >= trayTop + TrayH / 2.0;
            double anchorY = above ? Math.Max(c.Y, tray.Bottom + CursorGap) : Math.Min(c.Y, tray.Top - CursorGap);
            double anchorX = Math.Clamp(c.X, Left + CursorMouthW, Left + Width - CursorMouthW);
            anchorY = Math.Clamp(anchorY, Top + 2, Top + Height - 2);
            if (above ? anchorY <= tray.Bottom : anchorY >= tray.Top) return; // no room on that side (screen edge)
            _trayAbove = above;
            ApplyLayout(trayLeft, trayTop, anchorX, anchorY, moveWindow: false);
        }
        catch { }
    }

    /// <summary>Tray rectangle for the pointer position: centred on it, below it if it fits, else above.</summary>
    internal static (double Left, double Top, bool TrayAbove) ComputeCursorLayout(Point cursor, Rect work)
    {
        double left = cursor.X - TrayW / 2.0;
        left = Math.Max(work.Left + 8, Math.Min(left, work.Right - TrayW - 8));

        double top = cursor.Y + CursorGap;
        if (top + TrayH <= work.Bottom - 8)
        {
            return (left, top, false);
        }
        top = cursor.Y - CursorGap - TrayH;
        return (left, Math.Max(work.Top + 8, top), true);
    }

    /// <summary>Window size/position and genie region for a tray rectangle and a genie anchor point.</summary>
    private void ApplyLayout(double trayLeft, double trayTop, double anchorX, double anchorY, bool moveWindow = true)
    {
        // The window covers the tray, its shadow and the whole genie path to the anchor (which may be
        // far to the side when the tray opens at the pointer). Transparent parts let clicks through.
        double reach = _genieMouthW / 2.0 + 6;
        double winLeft = Math.Min(trayLeft - ShadowPad, anchorX - reach);
        double winRight = Math.Max(trayLeft + TrayW + ShadowPad, anchorX + reach);
        double winTop, winBottom;
        if (_trayAbove)
        {
            winTop = trayTop - ShadowPad;
            winBottom = Math.Max(trayTop + TrayH + ShadowPad, anchorY);
        }
        else
        {
            winTop = Math.Min(trayTop - ShadowPad, anchorY);
            winBottom = trayTop + TrayH + ShadowPad;
        }

        if (_followPointer)
        {
            // Pointer mode: span the whole work area up front, so closing into the pointer never moves the window
            winLeft = Math.Min(winLeft, _followArea.Left);
            winTop = Math.Min(winTop, _followArea.Top);
            winRight = Math.Max(winRight, _followArea.Right);
            winBottom = Math.Max(winBottom, _followArea.Bottom);
        }
        if (moveWindow)
        {
            Left = winLeft;
            Top = winTop;
            Width = winRight - winLeft;
            Height = winBottom - winTop;
        }
        else
        {
            winLeft = Left;
            winTop = Top;
        }

        _trayLeftWin = trayLeft - winLeft;
        _trayTopWin = trayTop - winTop;
        double anchorYWin = anchorY - winTop;
        if (_trayAbove)
        {
            _regionTop = _trayTopWin;
            _regionH = Math.Max(TrayH, anchorYWin - _trayTopWin);
        }
        else
        {
            _regionTop = Math.Min(anchorYWin, _trayTopWin);
            _regionH = Math.Max(TrayH, _trayTopWin + TrayH - _regionTop);
        }
        _petDx = anchorX - (trayLeft + TrayW / 2.0);
    }

    private static Rect GetWorkAreaForPoint(Point dipPoint)
    {
        try
        {
            Matrix toDevice = Matrix.Identity;
            var main = Application.Current?.MainWindow;
            var src = main != null ? PresentationSource.FromVisual(main) : null;
            if (src?.CompositionTarget != null)
            {
                toDevice = src.CompositionTarget.TransformToDevice;
            }

            var px = toDevice.Transform(dipPoint);
            var hMon = Interop.NativeMethods.MonitorFromPoint(
                new Interop.NativeMethods.POINT { X = (int)px.X, Y = (int)px.Y },
                Interop.NativeMethods.MONITOR_DEFAULTTONEAREST);
            var mi = new Interop.NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Interop.NativeMethods.MONITORINFO>() };
            if (hMon != IntPtr.Zero && Interop.NativeMethods.GetMonitorInfo(hMon, ref mi))
            {
                var fromDevice = toDevice;
                fromDevice.Invert();
                Point tl = fromDevice.Transform(new Point(mi.rcWork.left, mi.rcWork.top));
                Point br = fromDevice.Transform(new Point(mi.rcWork.right, mi.rcWork.bottom));
                return new Rect(tl, br);
            }
        }
        catch { }
        return SystemParameters.WorkArea;
    }

    // =====================================================================================
    // Genie animation
    // =====================================================================================

    private static bool ReducedMotion => Ui.Motion.Reduced;   // "Low animation" or Windows' animations off

    // ---- Genie driver ---------------------------------------------------------------------
    // One continuous progress value t (0 = inside the pet, 1 = full tray) drives everything, sampled
    // on every rendered frame (CompositionTarget.Rendering) from real elapsed time, so there are no
    // separate clocks to drift apart. Each slice is a Rectangle filled with an ImageBrush whose
    // Viewbox picks exactly its own band of the snapshot, so the GPU draws each pixel once
    // (the previous version drew the full snapshot into every slice and clipped it).
    // ---- Genie: drawn on the CPU into one bitmap, one device-pixel row at a time ----
    // (Software rendering: no GPU driver in the process, ~70 MB instead of ~180 MB. One bitmap per frame is
    // also far cheaper than ~120 brush-filled slices, and 1-px rows make the curve smoother than 2-px slices.)
    private WriteableBitmap? _genieBmp;
    private Image? _genieImage;
    private int[] _snapPx = Array.Empty<int>();   // tray snapshot, premultiplied BGRA
    private int _snapW, _snapH;                   // snapshot size (device px)
    private int _genieRows, _genieCols;           // genie bitmap size (device px)
    private double _dpiX = 1, _dpiY = 1;
    private double _regionTopSnapped;
    private double[] _rowSx = Array.Empty<double>(), _rowDx = Array.Empty<double>(), _rowStart = Array.Empty<double>();
    private bool HasGenie => _genieRows > 0;
    // Area drawn in the previous frame (device px, right/bottom exclusive): only that area and the new one
    // are cleared and handed to the compositor, not the whole bitmap.
    private int _lastTop, _lastBottom, _lastLeft, _lastRight;
    private double _genieHidden;            // flow offset where the content is fully inside the pet
    private int _genieDir;                  // +1 opening, -1 closing
    private double _genieDurMs;
    private double _genieT;                 // current pose (0 = in the pet, 1 = full tray)
    private TimeSpan? _genieLastFrame;
    private Action? _genieDone;

    private const double GenieOpenMs = 560;
    private const double GenieCloseMs = 470;

    private void RunGenieOpen()
    {
        if (ReducedMotion)
        {
            // Low animation: a quick pop out of the pet's side instead of the genie
            Ui.Motion.PopIn(_trayHost, PopOrigin(), PopDrift());
            _shadowHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120))
            {
                BeginTime = TimeSpan.FromMilliseconds(Ui.Motion.PopInMs * 0.45)   // after the tray has nearly reached full size
            });
            return;
        }

        UpdateLayout();
        var snapshot = SnapshotTray();
        if (snapshot == null)
        {
            _trayHost.Opacity = 1;
            _shadowHost.Opacity = 1;
            return;
        }

        BuildGenie(snapshot);
        _genieT = 0;
        ApplyGenie(0);
        StartGenie(+1, GenieOpenMs, OnGenieOpened);
    }

    /// <summary>Low-animation pop: scales from the pet's side of the tray (bottom when the tray is above the pet).</summary>
    private Point PopOrigin() => new(Math.Clamp(0.5 + _petDx / TrayW, 0.1, 0.9), _trayAbove ? 1 : 0);

    private Vector PopDrift() => new(Math.Clamp(_petDx * 0.04, -14, 14), _trayAbove ? 10 : -10);

    private void OnGenieOpened()
    {
        _trayHost.Opacity = 1;
        _shadowHost.Opacity = 1;
        ClearGenie();
    }

    public bool IsClosing => _isClosingAnimated;

    /// <summary>
    /// Called when the pet is clicked while the tray is still being sucked in: reverses the genie
    /// from its current pose so the tray comes straight back out, without waiting for the close.
    /// </summary>
    public bool TryReopen()
    {
        if (!_isClosingAnimated || !IsLoaded) return false;
        _isClosingAnimated = false;

        if (HasGenie)
        {
            StartGenie(+1, GenieOpenMs, OnGenieOpened);
        }
        else
        {
            // reduced-motion fade path
            _trayHost.BeginAnimation(OpacityProperty, new DoubleAnimation(_trayHost.Opacity, 1, TimeSpan.FromMilliseconds(120)));
            _shadowHost.BeginAnimation(OpacityProperty, new DoubleAnimation(_shadowHost.Opacity, 1, TimeSpan.FromMilliseconds(120)));
        }
        Activate();
        return true;
    }

    public void AnimateClose(Action? onClosed = null)
    {
        if (_isClosingAnimated) return;
        _isClosingAnimated = true;
        _notesView?.DropBlankSelection();   // an untouched new note isn't kept
        var ql = _quickLook;
        _quickLook = null;
        try { ql?.Close(); } catch { }
        _toastTimer?.Stop();

        void Finish()
        {
            try
            {
                onClosed?.Invoke();
                Close();
            }
            catch { }
        }

        bool midOpen = _genieRunning && HasGenie;
        if (!midOpen) RetargetToPointer();

        if (ReducedMotion || !IsLoaded)
        {
            _shadowHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(50)));
            Ui.Motion.PopOut(_trayHost, PopOrigin(), PopDrift(), Finish);
            return;
        }

        // Still opening? Reverse from the current pose instead of restarting.
        if (midOpen)
        {
            StartGenie(-1, GenieCloseMs, Finish);
            return;
        }

        StopGenie();
        _trayHost.BeginAnimation(OpacityProperty, null);
        _trayHost.Opacity = 1;
        var snapshot = SnapshotTray();
        if (snapshot == null)
        {
            Finish();
            return;
        }

        BuildGenie(snapshot);
        _genieT = 1;
        ApplyGenie(1);
        _trayHost.Opacity = 0;
        StartGenie(-1, GenieCloseMs, Finish);
    }

    private void StartGenie(int dir, double durMs, Action onDone)
    {
        _genieDir = dir;
        _genieDurMs = durMs;
        _genieLastFrame = null;
        _genieDone = onDone;
        _genieRunning = true;
        CompositionTarget.Rendering -= OnGenieFrame;
        CompositionTarget.Rendering += OnGenieFrame;
    }

    private void StopGenie()
    {
        CompositionTarget.Rendering -= OnGenieFrame;
        ClearGenie();
    }

    private void ClearGenie()
    {
        _genieLayer.Children.Clear();
        _genieImage = null;
        _genieBmp = null;
        _snapPx = Array.Empty<int>();
        _genieRows = _genieCols = 0;
        _genieRunning = false;
    }

    private void OnGenieFrame(object? sender, EventArgs e)
    {
        if (e is not RenderingEventArgs re) return;
        if (_genieLastFrame == re.RenderingTime) return; // Rendering can fire more than once per frame

        // Integrate the pose from real frame time; this lets the animation reverse mid-way seamlessly.
        if (_genieLastFrame is TimeSpan last)
        {
            double dt = (re.RenderingTime - last).TotalMilliseconds;
            _genieT = Clamp01(_genieT + _genieDir * dt / _genieDurMs);
        }
        _genieLastFrame = re.RenderingTime;
        ApplyGenie(_genieT);

        if ((_genieDir > 0 && _genieT >= 1) || (_genieDir < 0 && _genieT <= 0))
        {
            CompositionTarget.Rendering -= OnGenieFrame;
            var done = _genieDone;
            _genieDone = null;
            done?.Invoke();
        }
    }

    private static double Clamp01(double x) => x < 0 ? 0 : x > 1 ? 1 : x;
    private static double EaseInOutCubic(double x) => x < 0.5 ? 4 * x * x * x : 1 - Math.Pow(-2 * x + 2, 3) / 2;
    private static double EaseOutCubic(double x) => 1 - Math.Pow(1 - x, 3);
    private static double SmoothStep(double x) => x * x * (3 - 2 * x);

    /// <summary>
    /// Pose of the genie at progress t.
    ///  - Flow (t 0 to 0.74): the content slides out of the pet through the funnel (ease in-out).
    ///  - Fan  (t 0.36 to 1): the funnel relaxes into the rectangle, starting at the far edge and
    ///    rolling towards the pet, so the curve "unbends" like macOS instead of snapping open.
    /// Closing plays the same pose backwards: the pet side pinches first, then the content is sucked in.
    /// </summary>
    private unsafe void ApplyGenie(double t)
    {
        // The shadow is not part of the snapshot; it fades with the last stretch of the pose so the
        // hand-over to the live tray (and back) has no visible step.
        _shadowHost.Opacity = SmoothStep(Clamp01((t - 0.72) / 0.28));
        var bmp = _genieBmp;
        if (bmp == null) return;

        double flow = EaseInOutCubic(Clamp01(t / 0.74));
        double offsetPx = _genieHidden * (1 - flow) * _dpiY;
        double centreBase = (_trayLeftWin + TrayW / 2) * _dpiX;
        double trayTopPx = _trayTopWin * _dpiY, regionTopPx = _regionTopSnapped * _dpiY;
        int cols = _genieCols, snapW = _snapW, snapH = _snapH;

        bmp.Lock();
        try
        {
            int* dst0 = (int*)bmp.BackBuffer;
            int stride = bmp.BackBufferStride / 4;
            int curTop = int.MaxValue, curBottom = 0, curLeft = int.MaxValue, curRight = 0;
            fixed (int* src0 = _snapPx)
            {
                for (int r = 0; r < _genieRows; r++)
                {
                    int* d = dst0 + r * stride;
                    if (r >= _lastTop && r < _lastBottom && _lastRight > _lastLeft)
                    {
                        new Span<int>(d + _lastLeft, _lastRight - _lastLeft).Clear();
                    }

                    // Which band of the snapshot this row shows (fractional: blended between two rows)
                    double cy = regionTopPx + r - trayTopPx - offsetPx;
                    if (cy <= -1 || cy >= snapH) continue;

                    double fan = SmoothStep(EaseOutCubic(Clamp01((t - _rowStart[r]) / 0.34)));
                    double sx = _rowSx[r] + (1 - _rowSx[r]) * fan;
                    double dx = _rowDx[r] * (1 - fan) * _dpiX;

                    int y0 = (int)Math.Floor(cy);
                    int wy1 = (int)((cy - y0) * 256);
                    int* row0 = y0 >= 0 ? src0 + y0 * snapW : null;
                    int* row1 = y0 + 1 < snapH && wy1 > 0 ? src0 + (y0 + 1) * snapW : null;

                    // scale around the tray centre, then drift towards the pet
                    double left = centreBase + dx - snapW * sx / 2;
                    int x0 = Math.Max(0, (int)Math.Floor(left)), x1 = Math.Min(cols, (int)Math.Ceiling(left + snapW * sx));
                    if (x1 <= x0) continue;
                    if (r < curTop) curTop = r;
                    curBottom = r + 1;
                    if (x0 < curLeft) curLeft = x0;
                    if (x1 > curRight) curRight = x1;
                    // Source x in 16.16 fixed point, stepped per destination pixel (no per-pixel division)
                    double inv = 1 / sx;
                    long u = (long)(((x0 + 0.5 - left) * inv - 0.5) * 65536);
                    long du = (long)(inv * 65536);
                    for (int x = x0; x < x1; x++, u += du)
                    {
                        int ix = (int)(u >> 16);                 // floor (arithmetic shift)
                        int wx1 = (int)((u >> 8) & 0xFF);
                        uint c00 = 0, c01 = 0, c10 = 0, c11 = 0;
                        if (ix >= 0 && ix < snapW)
                        {
                            if (row0 != null) c00 = (uint)row0[ix];
                            if (row1 != null) c10 = (uint)row1[ix];
                        }
                        if (ix + 1 >= 0 && ix + 1 < snapW && wx1 != 0)
                        {
                            if (row0 != null) c01 = (uint)row0[ix + 1];
                            if (row1 != null) c11 = (uint)row1[ix + 1];
                        }
                        uint top = wx1 == 0 ? c00 : Lerp(c00, c01, wx1);
                        uint px = wy1 == 0 ? top : Lerp(top, wx1 == 0 ? c10 : Lerp(c10, c11, wx1), wy1);
                        d[x] = (int)px;
                    }
                }
            }
            int dTop = Math.Min(curTop, _lastTop), dBottom = Math.Max(curBottom, _lastBottom);
            int l = Math.Min(curLeft, _lastLeft), rgt = Math.Max(curRight, _lastRight);
            if (dBottom > dTop && rgt > l) bmp.AddDirtyRect(new Int32Rect(l, dTop, rgt - l, dBottom - dTop));
            _lastTop = curTop; _lastBottom = curBottom; _lastLeft = curLeft; _lastRight = curRight;
        }
        finally
        {
            bmp.Unlock();
        }
    }

    /// <summary>Renders the glass tray (without shadow) into a bitmap at the window's DPI.</summary>
    private BitmapSource? SnapshotTray()
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int pw = (int)Math.Ceiling(TrayW * dpi.DpiScaleX);
            int ph = (int)Math.Ceiling(TrayH * dpi.DpiScaleY);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                var vb = new VisualBrush(_rootBorder)
                {
                    Stretch = Stretch.Fill,
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(0, 0, TrayW, TrayH)
                };
                dc.DrawRectangle(vb, null, new Rect(0, 0, TrayW, TrayH));
            }
            var rtb = new RenderTargetBitmap(pw, ph, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the slice stack covering the region between the tray's far edge and the pet,
    /// shaped as genie.js's sine funnel (full width at the far edge, mouth width at the pet).
    /// </summary>
    /// <summary>Blends two premultiplied BGRA pixels, w = 0..256 towards b (two channels per multiply).</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    private static uint Lerp(uint a, uint b, int w)
    {
        uint iw = (uint)(256 - w), uw = (uint)w;
        uint rb = (((a & 0x00FF00FFu) * iw + (b & 0x00FF00FFu) * uw) >> 8) & 0x00FF00FFu;
        uint ag = (((a >> 8) & 0x00FF00FFu) * iw + ((b >> 8) & 0x00FF00FFu) * uw) & 0xFF00FF00u;
        return rb | ag;
    }

    private void BuildGenie(BitmapSource snapshot)
    {
        ClearGenie();
        try { var dpi = VisualTreeHelper.GetDpi(this); _dpiX = dpi.DpiScaleX; _dpiY = dpi.DpiScaleY; } catch { }

        _snapW = snapshot.PixelWidth;
        _snapH = snapshot.PixelHeight;
        _snapPx = new int[_snapW * _snapH];
        snapshot.CopyPixels(_snapPx, _snapW * 4, 0);

        // The bitmap sits exactly on the device-pixel grid: rows never overlap or leave seams
        _regionTopSnapped = Math.Round(_regionTop * _dpiY) / _dpiY;
        _genieRows = (int)Math.Ceiling((_regionH + (_regionTop - _regionTopSnapped)) * _dpiY);
        _genieCols = (int)Math.Ceiling(Width * _dpiX);
        double trayTopInRegion = _trayTopWin - _regionTop;
        _genieHidden = _trayAbove ? _regionH - trayTopInRegion : -(trayTopInRegion + TrayH);

        _rowSx = new double[_genieRows];
        _rowDx = new double[_genieRows];
        _rowStart = new double[_genieRows];
        for (int r = 0; r < _genieRows; r++)
        {
            double k = (r + 0.5) / _genieRows;
            if (!_trayAbove) k = 1 - k;
            double s = (1 - Math.Cos(Math.PI * k)) / 2;   // genie.js sine funnel
            _rowSx[r] = 1 + (_genieMouthW / TrayW - 1) * s;
            _rowDx[r] = _petDx * s;
            _rowStart[r] = 0.36 + 0.30 * k;
        }

        _genieBmp = new WriteableBitmap(_genieCols, _genieRows, 96 * _dpiX, 96 * _dpiY, PixelFormats.Pbgra32, null);
        _lastTop = int.MaxValue; _lastBottom = 0; _lastLeft = int.MaxValue; _lastRight = 0; // nothing drawn yet
        _genieImage = new Image
        {
            Source = _genieBmp,
            Width = _genieCols / _dpiX,
            Height = _genieRows / _dpiY,
            Stretch = Stretch.Fill,
            IsHitTestVisible = false
        };
        RenderOptions.SetBitmapScalingMode(_genieImage, BitmapScalingMode.NearestNeighbor);
        Canvas.SetLeft(_genieImage, 0);
        Canvas.SetTop(_genieImage, _regionTopSnapped);
        _genieLayer.Children.Add(_genieImage);
    }

    // =====================================================================================
    // Building items
    // =====================================================================================

    private void OnStoreChanged()
    {
        Dispatcher.InvokeAsync(RebuildItems);
    }

    private void SetListView(bool list)
    {
        _isListView = list;
        _gridBtn.IsChecked = !list;
        _listBtn.IsChecked = list;
        ApplyListLayout();
        RebuildItems();
    }

    private void ApplyListLayout()
    {
        var panelFactory = new FrameworkElementFactory(typeof(StackPanel));
        panelFactory.SetValue(StackPanel.OrientationProperty, _isListView ? Orientation.Vertical : Orientation.Horizontal);
        _listBox.ItemsPanel = new ItemsPanelTemplate(panelFactory);
        if (_isListView)
        {
            ScrollViewer.SetHorizontalScrollBarVisibility(_listBox, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(_listBox, ScrollBarVisibility.Auto);
            _listBox.Padding = new Thickness(0, 2, 0, 2);
        }
        else
        {
            ScrollViewer.SetHorizontalScrollBarVisibility(_listBox, ScrollBarVisibility.Auto);
            ScrollViewer.SetVerticalScrollBarVisibility(_listBox, ScrollBarVisibility.Disabled);
            // Top/left room so the ✕ (which sits half outside the card corner) never gets clipped
            _listBox.Padding = new Thickness(6, 12, 2, 0); // cards get CardGap/2 on each side, so the pin and ✕ that stick out of the card are never clipped
        }
    }

    private void RebuildItems()
    {
        var selectedIds = new HashSet<Guid>(GetSelectedBasketItems().Select(i => i.Id));

        _listBox.Items.Clear();
        _visuals.Clear();

        int count = _store.Items.Count;
        int cutCount = _store.Items.Count(i => i.IsCut);
        string itemsLabel = count == 1 ? "1 item" : $"{count} items";
        _headerCountText.Text = cutCount > 0 ? $"{itemsLabel} · {cutCount} cut" : itemsLabel;
        _emptyPanel.Visibility = count == 0 && FilesTab ? Visibility.Visible : Visibility.Collapsed;
        _dragAllBtn.IsEnabled = count > 0;

        var newKnown = new HashSet<Guid>();
        foreach (var item in OrderForDisplay(_store.Items, _sortMode))
        {
            newKnown.Add(item.Id);
            var container = new ListBoxItem
            {
                Tag = item,
                Margin = _isListView ? new Thickness(0, 0, 0, 2) : new Thickness(CardGap / 2, 0, CardGap / 2, 0),
                Style = (Style)_styles["PtListItem"]
            };
            var iv = _isListView ? CreateRow(item, container) : CreateCard(item, container);
            container.Content = iv.Root;
            AutomationPropertiesHelper.SetName(container, $"{item.DisplayName}, {item.SizeFormatted}{(item.IsCut ? ", cut" : "")}");
            _visuals[container] = iv;
            _listBox.Items.Add(container);

            if (selectedIds.Contains(item.Id))
            {
                container.IsSelected = true;
            }

            bool isNew = _hasBuiltOnce && !_knownIds.Contains(item.Id);
            if (isNew || _animateInIds.Contains(item.Id))
            {
                PlayEnter(iv, _animateInIds.Contains(item.Id) ? _animateInIdsOrder(item.Id) : 0);
            }
        }

        _animateInIds.Clear();
        _knownIds = newKnown;
        _hasBuiltOnce = true;
        UpdateSelectionVisuals();
    }

    // Stagger order for restored items (Undo): their position among the restored set.
    private int _animateInIdsOrder(Guid id)
    {
        int order = 0;
        foreach (var item in _store.Items)
        {
            if (item.Id == id) return order;
            if (_animateInIds.Contains(item.Id)) order++;
        }
        return order;
    }

    private ItemVisual CreateCard(BasketItem item, ListBoxItem container)
    {
        var cat = Categorize(item.DisplayName);
        var thumbSrc = GetThumb(item.FilePath, 192);
        bool fill = thumbSrc != null && FillThumbExts.Contains(cat.Ext);

        var scale = new ScaleTransform(1, 1);
        var shift = new TranslateTransform();
        var rootTransform = new TransformGroup { Children = { scale, shift } };
        var root = new Grid
        {
            Width = CardW,
            Height = CardH,
            Tag = item,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = rootTransform
        };
        Tip(root, BuildTooltip(item), 600);

        var ring = new Border
        {
            Margin = new Thickness(-3),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(3),
            BorderBrush = Brushes.Transparent,
            IsHitTestVisible = false
        };

        var lift = new TranslateTransform();
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = CardFill,
            BorderBrush = item.IsCut ? Brushes.Transparent : CardStroke,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
            RenderTransform = lift
        };

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(CardThumbH) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(6) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var thumbGrid = new Grid();
        var thumb = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = fill ? new ImageBrush(thumbSrc) { Stretch = Stretch.UniformToFill } : B(0x4D00_0000)
        };
        if (!fill && thumbSrc != null)
        {
            var icon = new Image { Source = thumbSrc, Width = 36, Height = 36, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            thumb.Child = icon;
        }
        thumbGrid.Children.Add(thumb);

        if (cat.IsVideo && fill)
        {
            thumbGrid.Children.Add(new Border
            {
                Width = 30,
                Height = 30,
                CornerRadius = new CornerRadius(15),
                Background = B(0x7300_0000),
                BorderBrush = B(0x4DFF_FFFF),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = GlyphPlay,
                    FontFamily = IconFont,
                    FontSize = 11,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(2, 0, 0, 0)
                }
            });
        }

        thumbGrid.Children.Add(CreateBadge(cat, 9.5, new Thickness(6, 6, 0, 0), HorizontalAlignment.Left, VerticalAlignment.Top));
        if (item.IsCut)
        {
            thumbGrid.Children.Add(CreateCutMark());
        }
        Grid.SetRow(thumbGrid, 0);
        grid.Children.Add(thumbGrid);

        var name = new TextBlock
        {
            Text = FitMiddle(item.DisplayName, CardW - 14, 11.5, FontWeights.SemiBold),
            Foreground = TextBrush,
            FontWeight = FontWeights.SemiBold,
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetRow(name, 2);
        grid.Children.Add(name);

        var meta = new TextBlock
        {
            Text = MetaText(item),
            Foreground = item.IsCut && !item.IsMissing ? CutText : TextMuted,
            FontSize = 10.5,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 1, 0, 0)
        };
        Grid.SetRow(meta, 3);
        grid.Children.Add(meta);
        card.Child = grid;
        if (item.IsMissing) card.Opacity = 0.5; // original moved or deleted since it was added

        root.Children.Add(ring);
        root.Children.Add(card);
        if (item.IsCut)
        {
            root.Children.Add(new Rectangle
            {
                RadiusX = 8,
                RadiusY = 8,
                Stroke = CutDash,
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                IsHitTestVisible = false,
                RenderTransform = lift
            });
        }

        var delete = CreateDeleteButton(item);
        delete.HorizontalAlignment = HorizontalAlignment.Right;
        delete.VerticalAlignment = VerticalAlignment.Top;
        delete.Margin = new Thickness(0, -6, -6, 0);
        root.Children.Add(delete);

        var pin = CreatePinButton(item);
        pin.HorizontalAlignment = HorizontalAlignment.Left;
        pin.VerticalAlignment = VerticalAlignment.Top;
        pin.Margin = new Thickness(-6, -6, 0, 0);
        root.Children.Add(pin);

        var iv = new ItemVisual
        {
            Item = item,
            Container = container,
            Root = root,
            Card = card,
            Ring = ring,
            Delete = delete,
            Pin = pin,
            Lift = lift,
            Scale = scale,
            Shift = shift,
            IsRow = false
        };
        WireHover(iv);
        delete.Click += (_, e) =>
        {
            e.Handled = true;
            RemoveWithAnimation(new[] { iv });
        };
        return iv;
    }

    private ItemVisual CreateRow(BasketItem item, ListBoxItem container)
    {
        var cat = Categorize(item.DisplayName);
        var thumbSrc = GetThumb(item.FilePath, 96);
        bool fill = thumbSrc != null && FillThumbExts.Contains(cat.Ext);

        var scale = new ScaleTransform(1, 1);
        var shift = new TranslateTransform();
        var root = new Grid
        {
            Height = RowH,
            Tag = item,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new TransformGroup { Children = { scale, shift } }
        };
        Tip(root, BuildTooltip(item), 600);

        var bg = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1)
        };
        root.Children.Add(bg);

        var g = new Grid { Margin = new Thickness(8, 0, 8, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });

        var icon = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(6),
            Background = fill ? new ImageBrush(thumbSrc) { Stretch = Stretch.UniformToFill } : B(0x4000_0000),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (!fill && thumbSrc != null)
        {
            icon.Child = new Image { Source = thumbSrc, Width = 18, Height = 18, Stretch = Stretch.Uniform };
        }
        Grid.SetColumn(icon, 0);
        g.Children.Add(icon);

        var name = new TextBlock
        {
            Text = item.DisplayName,
            Foreground = TextBrush,
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 10, 0)
        };
        Grid.SetColumn(name, 1);
        g.Children.Add(name);

        var badge = CreateBadge(cat, 9, new Thickness(0), HorizontalAlignment.Left, VerticalAlignment.Center);
        Grid.SetColumn(badge, 2);
        g.Children.Add(badge);

        var size = new TextBlock
        {
            Text = MetaText(item),
            Foreground = item.IsCut && !item.IsMissing ? CutText : TextMuted,
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(size, 3);
        g.Children.Add(size);

        var delete = CreateDeleteButton(item);
        delete.HorizontalAlignment = HorizontalAlignment.Right;
        delete.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(delete, 5);
        g.Children.Add(delete);

        var rowPin = CreatePinButton(item);
        rowPin.HorizontalAlignment = HorizontalAlignment.Right;
        rowPin.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(rowPin, 4);
        g.Children.Add(rowPin);
        root.Children.Add(g);
        if (item.IsMissing) g.Opacity = 0.5;

        var iv = new ItemVisual
        {
            Item = item,
            Container = container,
            Root = root,
            Card = bg,
            Delete = delete,
            Pin = rowPin,
            Lift = new TranslateTransform(),
            Scale = scale,
            Shift = shift,
            IsRow = true
        };
        WireHover(iv);
        delete.Click += (_, e) =>
        {
            e.Handled = true;
            RemoveWithAnimation(new[] { iv });
        };
        return iv;
    }

    // ---- Item menu (right-click) -------------------------------------------------------------

    private void ShowItemMenu(ItemVisual iv)
    {
        var item = iv.Item;
        // Pin / Remove act on the whole selection when the clicked card is part of it.
        var targets = GetSelectedBasketItems();
        if (!targets.Contains(item)) targets = new List<BasketItem> { item };
        bool many = targets.Count > 1;
        bool exists = !item.IsMissing;
        string? folder = SafeDirectoryName(item.FilePath);

        var menu = Ui.MenuTheme.CreateMenu();

        var open = Ui.MenuTheme.Item("\uE8E5", "Open", "Enter", () => OpenItem(item));
        open.IsEnabled = exists;
        menu.Items.Add(open);

        var look = Ui.MenuTheme.Item("\uE8A1", "Quick Look", "Space", () => OpenQuickLook(item));
        look.IsEnabled = exists;
        menu.Items.Add(look);

        var reveal = Ui.MenuTheme.Item("\uE838", "Show in folder", null, () => RevealInExplorer(item.FilePath));
        reveal.IsEnabled = exists || (folder != null && Directory.Exists(folder));
        menu.Items.Add(reveal);

        menu.Items.Add(Ui.MenuTheme.Item("\uE8C8", "Copy path", null, () =>
        {
            try { Clipboard.SetText(item.FilePath); } catch { }
        }));

        menu.Items.Add(new Separator());

        bool pinAll = targets.Any(t => !t.IsPinned);
        string pinLabel = (pinAll ? "Pin" : "Unpin") + (many ? $" {targets.Count} items" : "");
        menu.Items.Add(Ui.MenuTheme.Item(pinAll ? "\uE718" : "\uE77A", pinLabel, "P",
            () => _store.SetPinned(targets, pinAll)));

        string removeLabel = "Remove from tray" + (many ? $" ({targets.Count})" : "");
        menu.Items.Add(Ui.MenuTheme.Item("\uE74D", removeLabel, "Del", () =>
        {
            var visuals = _visuals.Values.Where(v => targets.Contains(v.Item)).ToList();
            RemoveWithAnimation(visuals);
        }));

        menu.PlacementTarget = iv.Root;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private static string? SafeDirectoryName(string path)
    {
        try { return Path.GetDirectoryName(path); } catch { return null; }
    }

    private static void OpenItem(BasketItem item)
    {
        if (item.IsMissing) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(item.FilePath) { UseShellExecute = true });
        }
        catch { }
    }

    public static void RevealPath(string filePath) => RevealInExplorer(filePath);

    /// <summary>True when a screen point (device px) is on the tray or on its Quick Look window.</summary>
    public bool ContainsScreenPointPx(Point px)
    {
        Rect tray = GetTrayScreenRectPx();
        if (!tray.IsEmpty && tray.Contains(px)) return true;
        Rect ql = _quickLook?.GetPanelScreenRectPx() ?? Rect.Empty;
        return !ql.IsEmpty && ql.Contains(px);
    }

    // =====================================================================================
    // Quick Look (Space)
    // =====================================================================================

    private void OpenQuickLook(BasketItem? item)
    {
        if (_quickLook != null)
        {
            _quickLook.AnimateClose();
            return;
        }
        var items = OrderForDisplay(_store.Items, _sortMode).ToList();
        if (items.Count == 0) return;
        item ??= GetSelectedBasketItems().FirstOrDefault() ?? items[0];
        int index = Math.Max(0, items.IndexOf(item));

        var source = PresentationSource.FromVisual(this);
        Matrix toDip = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        Point CardCentreDip(BasketItem it)
        {
            var iv = _visuals.Values.FirstOrDefault(v => v.Item.Id == it.Id);
            if (iv == null || !iv.Root.IsVisible) return toDip.Transform(_trayHost.PointToScreen(new Point(TrayW / 2, TrayH / 2)));
            return toDip.Transform(iv.Root.PointToScreen(new Point(iv.Root.ActualWidth / 2, iv.Root.ActualHeight / 2)));
        }
        Rect trayDip = new Rect(toDip.Transform(_trayHost.PointToScreen(new Point(0, 0))), toDip.Transform(_trayHost.PointToScreen(new Point(TrayW, TrayH))));

        var ql = new Preview.QuickLookWindow(items, GetSelectedBasketItems(), index, CardCentreDip(items[index]), trayDip, _styles,
            open: OpenItem,
            reveal: it => RevealInExplorer(it.FilePath),
            onIndexChanged: i => SelectOnly(items[i]),
            addToTray: path => _store.AddRef(path, "CONVERT"))
        {
            Owner = this
        };
        _quickLook = ql;
        ql.Closed += (_, _) =>
        {
            if (ReferenceEquals(_quickLook, ql)) _quickLook = null;
            if (IsLoaded && !_isClosingAnimated)
            {
                Activate();
                _listBox.Focus();
            }
        };
        // keep a multi-selection (the Convert bubble can apply to all of it); otherwise select the previewed card
        if (!GetSelectedBasketItems().Any(i => i.Id == items[index].Id)) SelectOnly(items[index]);
        ql.Show();
    }

    private void SelectOnly(BasketItem item)
    {
        var iv = _visuals.Values.FirstOrDefault(v => v.Item.Id == item.Id);
        if (iv == null) return;
        _listBox.SelectedItems.Clear();
        iv.Container.IsSelected = true;
        iv.Container.BringIntoView();
    }

    /// <summary>Explorer arguments: select the file, or just open its folder when the file is gone.</summary>
    internal static string? BuildRevealArguments(string filePath)
    {
        if (File.Exists(filePath)) return $"/select,\"{filePath}\"";
        string? folder = SafeDirectoryName(filePath);
        return folder != null && Directory.Exists(folder) ? $"\"{folder}\"" : null;
    }

    private static void RevealInExplorer(string filePath)
    {
        string? args = BuildRevealArguments(filePath);
        if (args == null) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch { }
    }

    private static readonly Geometry PinShape = CreatePinShape();

    private static Geometry CreatePinShape()
    {
        // Simple push-pin: head, collar and needle, symmetric around x = 5
        var g = Geometry.Parse("M3,0 L7,0 L6.3,3.6 L8.4,5.6 L5.6,5.6 L5,10 L4.4,5.6 L1.6,5.6 L3.7,3.6 Z");
        g.Freeze();
        return g;
    }

    private Button CreatePinButton(BasketItem item)
    {
        var btn = new Button
        {
            Style = (Style)_styles["PtCornerButton"],
            Content = new System.Windows.Shapes.Path
            {
                Data = PinShape,
                Fill = Brushes.White,
                Width = 9,
                Height = 11,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            },
            // Pinned: always visible, accent blue. Unpinned: appears on hover like the ✕.
            Opacity = item.IsPinned ? 1 : 0,
            IsHitTestVisible = item.IsPinned
        };
        if (item.IsPinned) btn.Background = Accent;
        Tip(btn, item.IsPinned ? "Unpin" : "Pin (kept when clearing the tray)");
        AutomationPropertiesHelper.SetName(btn, item.IsPinned ? $"Unpin {item.DisplayName}" : $"Pin {item.DisplayName}");
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            _store.SetPinned(item, !item.IsPinned);
        };
        return btn;
    }

    /// <summary>Display order: pinned items first, then the chosen sort. The store order is "Recent".</summary>
    internal static List<BasketItem> OrderForDisplay(IEnumerable<BasketItem> items, SortMode mode)
    {
        var list = items.ToList();
        var recentRank = list.Select((item, index) => (item, index)).ToDictionary(x => x.item, x => x.index);
        IOrderedEnumerable<BasketItem> ordered = list.OrderByDescending(i => i.IsPinned);
        ordered = mode switch
        {
            SortMode.Name => ordered.ThenBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            SortMode.Size => ordered.ThenByDescending(i => i.FileSizeBytes),
            SortMode.Type => ordered.ThenBy(i => Path.GetExtension(i.DisplayName), StringComparer.OrdinalIgnoreCase)
                                    .ThenBy(i => i.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            _ => ordered.ThenBy(i => recentRank[i])
        };
        return ordered.ToList();
    }

    private static readonly (SortMode Mode, string Label)[] SortOptions =
    {
        (SortMode.Recent, "Recently added"),
        (SortMode.Name, "Name"),
        (SortMode.Size, "Size"),
        (SortMode.Type, "Type")
    };

    private void ShowSortMenu()
    {
        var menu = Ui.MenuTheme.CreateMenu();
        foreach (var (mode, label) in SortOptions)
        {
            var item = Ui.MenuTheme.Item(mode == _sortMode ? "\uE73E" : "", label, null, () =>
            {
                _sortMode = mode;
                SaveSortMode(mode);
                UpdateSortTooltip();
                RebuildItems();
            });
            menu.Items.Add(item);
        }
        menu.PlacementTarget = _sortBtn;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void UpdateSortTooltip()
    {
        string label = SortOptions.First(o => o.Mode == _sortMode).Label;
        Tip(_sortBtn, $"Sort: {label}");
        AutomationPropertiesHelper.SetName(_sortBtn, $"Sort: {label}");
    }

    private static string DrawerSettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Monstray", "drawer_settings.json");

    private static SortMode LoadSortMode()
    {
        try
        {
            if (File.Exists(DrawerSettingsPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(DrawerSettingsPath));
                if (doc.RootElement.TryGetProperty("sort", out var v) && Enum.TryParse(v.GetString(), out SortMode m))
                {
                    return m;
                }
            }
        }
        catch { }
        return SortMode.Recent;
    }

    private static void SaveSortMode(SortMode mode) => SaveSetting("sort", mode.ToString());

    private static string? LoadSetting(string key)
    {
        try
        {
            if (File.Exists(DrawerSettingsPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(DrawerSettingsPath));
                if (doc.RootElement.TryGetProperty(key, out var v)) return v.GetString();
            }
        }
        catch { }
        return null;
    }

    /// <summary>Writes one key of drawer_settings.json and keeps the others (sort, last tab).</summary>
    private static void SaveSetting(string key, string value)
    {
        try
        {
            var all = new Dictionary<string, string>();
            if (File.Exists(DrawerSettingsPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(DrawerSettingsPath));
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (p.Value.ValueKind == System.Text.Json.JsonValueKind.String) all[p.Name] = p.Value.GetString() ?? "";
                }
            }
            all[key] = value;
            Directory.CreateDirectory(Path.GetDirectoryName(DrawerSettingsPath)!);
            File.WriteAllText(DrawerSettingsPath, System.Text.Json.JsonSerializer.Serialize(all));
        }
        catch { }
    }

    // =====================================================================================
    // Files | Timer tabs
    // =====================================================================================

    private void EnsureTimerView()
    {
        if (_timerView != null || _timer == null || _toolsPanel == null || _contentGrid == null) return;
        _timerView = new TimerView(_timer);
        _timerView.ModeBar.Margin = new Thickness(0, 0, 8, 0);
        _timerView.ModeBar.Visibility = Visibility.Collapsed;
        _toolsPanel.Children.Insert(0, _timerView.ModeBar);
        _timerView.Visibility = Visibility.Collapsed;
        _contentGrid.Children.Insert(_contentGrid.Children.IndexOf(_toast), _timerView); // under the toast
    }

    private void EnsureNotesView()
    {
        if (_notesView != null || _toolsPanel == null || _contentGrid == null) return;
        _notesView = new Notes.NotesView(Notes.NoteStore.Current, msg => ShowToast(msg, canUndo: false), AddNoteToFiles);
        _notesView.ToolBar.Visibility = Visibility.Collapsed;
        _toolsPanel.Children.Insert(0, _notesView.ToolBar);
        _notesView.Visibility = Visibility.Collapsed;
        _contentGrid.Children.Insert(_contentGrid.Children.IndexOf(_toast), _notesView); // under the toast
    }

    private void ShowTab(string tab, bool save)
    {
        if (tab is not ("files" or "timer" or "notes") || (tab == "timer" && _timer == null)) tab = "files";
        if (tab == "timer") EnsureTimerView();
        if (tab == "notes") EnsureNotesView();
        if (_tab == "notes" && tab != "notes") _notesView?.DropBlankSelection();
        _tab = tab;
        bool files = tab == "files", timer = tab == "timer", notes = tab == "notes";
        if (_filesTabBtn != null) Pill.SetOn(_filesTabBtn, files);
        if (_timerTabBtn != null) Pill.SetOn(_timerTabBtn, timer);
        if (_notesTabBtn != null) Pill.SetOn(_notesTabBtn, notes);

        _listBox.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        _overlayCanvas.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        _emptyPanel.Visibility = files && _store.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_timerView != null)
        {
            _timerView.Visibility = timer ? Visibility.Visible : Visibility.Collapsed;
            _timerView.ModeBar.Visibility = timer ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_notesView != null)
        {
            _notesView.Visibility = notes ? Visibility.Visible : Visibility.Collapsed;
            _notesView.ToolBar.Visibility = notes ? Visibility.Visible : Visibility.Collapsed;
        }
        if (_toolsPanel != null)
        {
            foreach (UIElement c in _toolsPanel.Children)
            {
                if (ReferenceEquals(c, _closeBtnRef) ||
                    (_timerView != null && ReferenceEquals(c, _timerView.ModeBar)) ||
                    (_notesView != null && ReferenceEquals(c, _notesView.ToolBar))) continue;
                c.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        UpdateSelectionVisuals();
        if (notes) _notesView!.FocusEditor();
        else if (Keyboard.FocusedElement is TextBox) { if (files) _listBox.Focus(); else Focus(); }
        if (save) SaveSetting("tab", tab);
    }

    /// <summary>"Add to Files": the note as a .txt in the tray, so it can be dragged into apps like any file.</summary>
    private async void AddNoteToFiles(Notes.Note note)
    {
        if (_ingestDrop == null) return;
        try
        {
            string dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Monstray", "notes-export");
            System.IO.Directory.CreateDirectory(dir);
            string name = string.Concat(note.Title.Split(System.IO.Path.GetInvalidFileNameChars())).Trim();
            if (name.Length == 0) name = "Note";
            if (name.Length > 48) name = name[..48].Trim();
            string path = System.IO.Path.Combine(dir, name + ".txt");
            System.IO.File.WriteAllText(path, note.Text, new System.Text.UTF8Encoding(false));
            var data = new DataObject();
            data.SetData(DataFormats.FileDrop, new[] { path });
            ShowTab("files", save: false);
            int added = await _ingestDrop(data, false);
            if (added > 0) ShowToast($"{name}.txt added", canUndo: false);
        }
        catch { }
    }

    /// <summary>Green dot on the Timer tab while something is counting.</summary>
    private void UpdateTimerDot()
    {
        if (_timerDot != null && _timer != null)
        {
            _timerDot.Visibility = _timer.IsActive ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private Button CreateDeleteButton(BasketItem item)
    {
        var btn = new Button
        {
            Style = (Style)_styles["PtDeleteButton"],
            // Drawn as two strokes rather than an icon-font glyph: font metrics put the glyph's ink
            // off-centre, a symmetric path is centred exactly by layout.
            Content = new System.Windows.Shapes.Path
            {
                Data = CloseCross,
                Stroke = Brushes.White,
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                // Fixed even-sized box: (20 - 8) / 2 = 6 px on every side inside the 22 px ring,
                // so layout rounding cannot push it off-centre and the stroke overhang is symmetric.
                Width = 8,
                Height = 8,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                SnapsToDevicePixels = false
            },
            Opacity = 0,
            IsHitTestVisible = false // only clickable while it is visible
        };
        Tip(btn, item.IsCut ? "Cancel cut (the original stays where it is)" : "Remove from tray");
        AutomationPropertiesHelper.SetName(btn, $"Remove {item.DisplayName} from tray");
        return btn;
    }

    private static Border CreateBadge(TypeCategory cat, double fontSize, Thickness margin, HorizontalAlignment h, VerticalAlignment v)
    {
        return new Border
        {
            HorizontalAlignment = h,
            VerticalAlignment = v,
            Margin = margin,
            Background = cat.BadgeBg,
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(6, 2, 6, 2),
            Child = new TextBlock
            {
                Text = cat.Label,
                Foreground = cat.BadgeFg,
                FontWeight = FontWeights.Bold,
                FontSize = fontSize
            }
        };
    }

    private static Border CreateCutMark()
    {
        return new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = CutOrange,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 6, 6),
            Child = new TextBlock
            {
                Text = GlyphCut,
                FontFamily = IconFont,
                FontSize = 11,
                Foreground = B(0xFF1C_1C1E),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private static string BuildTooltip(BasketItem item) =>
        $"{item.DisplayName}\nSize: {item.SizeFormatted}\nMode: {item.ModeBadge} ({item.SourceTag})\nPath: {item.FilePath}" +
        (item.IsMissing ? "\nOriginal file not found (moved or deleted)" : "");

    private static string MetaText(BasketItem item)
    {
        if (item.IsMissing) return "File not found";
        return item.IsCut ? $"Cut · {item.SizeFormatted}" : item.SizeFormatted;
    }

    private BitmapSource? GetThumb(string path, int size)
    {
        string key = $"{size}|{path}";
        long stamp = 0;
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists) stamp = fi.LastWriteTimeUtc.Ticks ^ fi.Length;
        }
        catch { }
        if (ThumbCache.TryGetValue(key, out var cached) && cached.Stamp == stamp) return cached.Image;
        var src = ThumbnailProvider.GetThumbnail(path, size);
        if (ThumbCache.Count >= ThumbCacheMax) ThumbCache.Clear(); // simple bound; refills from what is in the tray
        ThumbCache[key] = (stamp, src);
        return src;
    }

    // =====================================================================================
    // Item states & animations
    // =====================================================================================

    private void WireHover(ItemVisual iv)
    {
        // Right-click: item menu. Double-click: open the file.
        iv.Root.MouseRightButtonUp += (_, e) =>
        {
            if (iv.IsLeaving) return;
            if (!iv.Container.IsSelected)
            {
                _listBox.UnselectAll();
                iv.Container.IsSelected = true;
            }
            ShowItemMenu(iv);
            e.Handled = true;
        };
        iv.Root.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ClickCount == 2 && !iv.IsLeaving)
            {
                OpenItem(iv.Item);
                e.Handled = true;
            }
        };

        iv.Root.MouseEnter += (_, _) =>
        {
            if (iv.IsLeaving) return;
            iv.IsHover = true;
            ApplyVisualState(iv);
            iv.Delete.IsHitTestVisible = true;
            iv.Delete.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
            iv.Pin.IsHitTestVisible = true;
            iv.Pin.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
            if (!iv.IsRow)
            {
                iv.Lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-3, TimeSpan.FromMilliseconds(160))
                {
                    EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.6 }
                });
            }
        };
        iv.Root.MouseLeave += (_, _) =>
        {
            iv.IsHover = false;
            ApplyVisualState(iv);
            iv.Delete.IsHitTestVisible = false;
            iv.Delete.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(120)));
            iv.Pin.IsHitTestVisible = iv.Item.IsPinned;
            iv.Pin.BeginAnimation(OpacityProperty, new DoubleAnimation(iv.Item.IsPinned ? 1 : 0, TimeSpan.FromMilliseconds(120)));
            if (!iv.IsRow)
            {
                iv.Lift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(160)));
            }
        };
    }

    private void ApplyVisualState(ItemVisual iv)
    {
        bool selected = iv.Container.IsSelected;
        if (iv.IsRow)
        {
            iv.Card.Background = selected ? RowFillSelected : iv.IsHover ? RowFillHover : Brushes.Transparent;
            iv.Card.BorderBrush = selected ? RowStrokeSelected : Brushes.Transparent;
            return;
        }

        if (selected)
        {
            iv.Card.Background = AccentFill;
            iv.Card.BorderBrush = Accent;
            if (iv.Ring != null) iv.Ring.BorderBrush = AccentRing;
        }
        else
        {
            iv.Card.Background = iv.IsHover ? CardFillHover : CardFill;
            iv.Card.BorderBrush = iv.Item.IsCut ? Brushes.Transparent : CardStroke;
            if (iv.Ring != null) iv.Ring.BorderBrush = Brushes.Transparent;
        }
    }

    private static void PlayEnter(ItemVisual iv, int order)
    {
        var begin = TimeSpan.FromMilliseconds(order * 40);
        var dur = TimeSpan.FromMilliseconds(380);
        iv.Root.Opacity = 0;
        iv.Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)) { BeginTime = begin });
        if (iv.IsRow)
        {
            iv.Shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-12, 0, TimeSpan.FromMilliseconds(300))
            {
                BeginTime = begin,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            return;
        }
        var back = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        iv.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.82, 1, dur) { BeginTime = begin, EasingFunction = back });
        iv.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.82, 1, dur) { BeginTime = begin, EasingFunction = back });
        iv.Shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, dur)
        {
            BeginTime = begin,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    /// <summary>Plays the leave animation (shrink, fade, collapse the gap) then calls onDone once for all.</summary>
    private void PlayLeave(IReadOnlyList<ItemVisual> visuals, Action onDone)
    {
        if (visuals.Count == 0)
        {
            onDone();
            return;
        }

        int remaining = visuals.Count;
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        for (int i = 0; i < visuals.Count; i++)
        {
            var iv = visuals[i];
            iv.IsLeaving = true;
            iv.Delete.IsHitTestVisible = false;
            var begin = TimeSpan.FromMilliseconds(i * 35);
            var dur = TimeSpan.FromMilliseconds(220);

            iv.Root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(140)) { BeginTime = begin });
            ThicknessAnimation marginAnim;
            DoubleAnimation sizeAnim;
            if (iv.IsRow)
            {
                iv.Shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(16, dur) { BeginTime = begin, EasingFunction = ease });
                sizeAnim = new DoubleAnimation(RowH, 0, dur) { BeginTime = begin, EasingFunction = ease };
                marginAnim = new ThicknessAnimation(new Thickness(0), dur) { BeginTime = begin };
                iv.Root.BeginAnimation(HeightProperty, sizeAnim);
            }
            else
            {
                iv.Scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.7, dur) { BeginTime = begin, EasingFunction = ease });
                iv.Scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.7, dur) { BeginTime = begin, EasingFunction = ease });
                sizeAnim = new DoubleAnimation(CardW, 0, dur) { BeginTime = begin, EasingFunction = ease };
                marginAnim = new ThicknessAnimation(new Thickness(0), dur) { BeginTime = begin };
                iv.Root.BeginAnimation(WidthProperty, sizeAnim);
            }
            marginAnim.Completed += (_, _) =>
            {
                remaining--;
                if (remaining == 0) onDone();
            };
            iv.Container.BeginAnimation(MarginProperty, marginAnim);
        }
    }

    private void RemoveWithAnimation(IReadOnlyList<ItemVisual> visuals)
    {
        var items = visuals.Select(v => v.Item).ToList();
        PlayLeave(visuals, () => _store.RemoveManyFromDrawer(items));
    }

    private void ClearWithUndo()
    {
        var selected = GetSelectedBasketItems();
        // With nothing selected, "Clear tray" keeps pinned items.
        var targets = selected.Count > 0 ? selected : _store.GetClearableItems();
        if (targets.Count == 0)
        {
            if (_store.Items.Count > 0) ShowToast("Pinned items are kept", canUndo: false);
            return;
        }

        var removed = targets.Select(t => (t, _store.Items.IndexOf(t))).ToList();
        var visuals = _visuals.Values.Where(v => targets.Contains(v.Item)).OrderBy(v => _store.Items.IndexOf(v.Item)).ToList();

        PlayLeave(visuals, () =>
        {
            if (targets.Count == _store.Items.Count) _store.ClearAllFromDrawer();
            else _store.RemoveManyFromDrawer(targets);
            _lastCleared = removed;
            ShowToast(removed.Count == 1 ? "1 file cleared from the tray" : $"{removed.Count} files cleared from the tray");
        });
    }

    private void Undo()
    {
        if (_lastCleared.Count == 0) return;
        foreach (var (item, _) in _lastCleared) _animateInIds.Add(item.Id);
        var restore = _lastCleared;
        _lastCleared = new();
        HideToast();
        _store.RestoreItems(restore);
    }

    // =====================================================================================
    // Toast, empty state, drop overlay
    // =====================================================================================

    private (Border, TextBlock, ScaleTransform, TranslateTransform) CreateToast()
    {
        var text = new TextBlock
        {
            Foreground = TextBrush,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        };
        var undoBtn = new Button { Content = "Undo", Style = (Style)_styles["PtAccentButton"] };
        undoBtn.Click += (_, _) => Undo();

        var progress = new ScaleTransform(1, 1);
        var bar = new Border
        {
            Height = 2,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = B(0xFF4D_A3FF),
            RenderTransformOrigin = new Point(0, 0.5),
            RenderTransform = progress
        };

        var shift = new TranslateTransform();
        var grid = new Grid();
        grid.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(14, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { text, undoBtn }
        });
        grid.Children.Add(bar);

        var toast = new Border
        {
            Height = 42,
            CornerRadius = new CornerRadius(21),
            Background = B(0xFA1E_1E22),
            BorderBrush = B(0x24FF_FFFF),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 10),
            ClipToBounds = true,
            Visibility = Visibility.Collapsed,
            RenderTransform = shift,
            Child = grid
        };
        return (toast, text, progress, shift);
    }

    private void ShowToast(string message, bool canUndo = true)
    {
        _toastText.Text = message;
        if (FindVisualChild<Button>(_toast) is Button undoBtn)
        {
            undoBtn.Visibility = canUndo ? Visibility.Visible : Visibility.Collapsed;
        }
        _toast.Visibility = Visibility.Visible;
        _toast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200)));
        _toastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(12, 0, TimeSpan.FromMilliseconds(320))
        {
            EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 }
        });
        _toastProgress.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0, TimeSpan.FromSeconds(5)));

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer?.Stop();
            _lastCleared = new();
            HideToast();
        };
        _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer?.Stop();
        if (_toast.Visibility != Visibility.Visible) return;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(180));
        fade.Completed += (_, _) => _toast.Visibility = Visibility.Collapsed;
        _toast.BeginAnimation(OpacityProperty, fade);
        _toastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(8, TimeSpan.FromMilliseconds(180)));
    }

    private Grid CreateEmptyPanel()
    {
        var panel = new Grid { IsHitTestVisible = false, Margin = new Thickness(4, 2, 4, 4) };
        panel.Children.Add(new Rectangle
        {
            RadiusX = 8,
            RadiusY = 8,
            Stroke = B(0x2EFF_FFFF),
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 4, 3 }
        });

        var nudge = new TranslateTransform();
        var iconBox = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(12),
            Background = B(0x14FF_FFFF),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 8),
            Child = new TextBlock
            {
                Text = GlyphDrop,
                FontFamily = IconFont,
                FontSize = 18,
                Foreground = B(0xFFE5_E5EA),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                RenderTransform = nudge
            }
        };
        nudge.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 3, TimeSpan.FromMilliseconds(1100))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        });

        var sub = new TextBlock
        {
            Foreground = TextMuted,
            FontSize = 11.5,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 460,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        sub.Inlines.Add(new Run("Drop files here or on the pet, or paste with "));
        sub.Inlines.Add(new InlineUIContainer(new Border
        {
            Background = B(0x24FF_FFFF),
            BorderBrush = B(0x2EFF_FFFF),
            BorderThickness = new Thickness(1, 1, 1, 2),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 0, 5, 0),
            Margin = new Thickness(1, 0, 1, -3),
            Child = new TextBlock { Text = "Ctrl+V", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White }
        }));
        sub.Inlines.Add(new Run(". While dragging, press "));
        sub.Inlines.Add(new InlineUIContainer(new Border
        {
            Background = B(0x24FF_FFFF),
            BorderBrush = B(0x2EFF_FFFF),
            BorderThickness = new Thickness(1, 1, 1, 2),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 0, 5, 0),
            Margin = new Thickness(1, 0, 1, -3),
            Child = new TextBlock { Text = "C", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White }
        }));
        sub.Inlines.Add(new Run(" to catch ("));
        sub.Inlines.Add(new InlineUIContainer(new Border
        {
            Background = B(0x24FF_FFFF),
            BorderBrush = B(0x2EFF_FFFF),
            BorderThickness = new Thickness(1, 1, 1, 2),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(5, 0, 5, 0),
            Margin = new Thickness(1, 0, 1, -3),
            Child = new TextBlock { Text = "X", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White }
        }));
        sub.Inlines.Add(new Run(" to cut)."));

        panel.Children.Add(new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                iconBox,
                new TextBlock
                {
                    Text = "Your tray is empty",
                    Foreground = TextBrush,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 13,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 4)
                },
                sub
            }
        });
        return panel;
    }

    private static Grid CreateDropOverlay()
    {
        var overlay = new Grid { IsHitTestVisible = false, Visibility = Visibility.Collapsed, Margin = new Thickness(2, 0, 2, 2) };
        overlay.Children.Add(new Rectangle
        {
            RadiusX = 14,
            RadiusY = 14,
            Fill = B(0x290A_84FF),
            Stroke = B(0xFF4D_A3FF),
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 4, 3 }
        });
        overlay.Children.Add(new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = GlyphDrop,
                    FontFamily = IconFont,
                    FontSize = 20,
                    Foreground = B(0xFFCF_E4FF),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 6)
                },
                new TextBlock
                {
                    Text = "Drop to add to the tray",
                    Foreground = B(0xFFCF_E4FF),
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold
                }
            }
        });
        return overlay;
    }

    private void SetDropHighlight(bool on)
    {
        if (on == (_dropOverlay.Visibility == Visibility.Visible)) return;
        _dropOverlay.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _dropGlow.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _rootBorder.BorderBrush = on ? B(0xE60A_84FF) : TrayStroke;
        if (on)
        {
            _dropOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
        }
    }

    private void OnTrayDragEnter(object sender, DragEventArgs e) => OnTrayDragOver(sender, e);

    private void OnTrayDragOver(object sender, DragEventArgs e)
    {
        if (_isDraggingOut || _ingestDrop == null || _genieRunning || _isClosingAnimated)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        if (!FilesTab) ShowTab("files", save: false);
        bool shift = e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey);
        e.Effects = shift && e.AllowedEffects.HasFlag(DragDropEffects.Move) ? DragDropEffects.Move : DragDropEffects.Copy;
        SetDropHighlight(true);
        e.Handled = true;
    }

    private void OnTrayDragLeave(object sender, DragEventArgs e)
    {
        // DragLeave also fires when moving between child elements; only clear when really outside the tray.
        Point p = e.GetPosition(_trayHost);
        if (p.X < 0 || p.Y < 0 || p.X > TrayW || p.Y > TrayH)
        {
            SetDropHighlight(false);
        }
    }

    // =====================================================================================
    // Paste (Ctrl+V)
    // =====================================================================================

    /// <summary>
    /// Ctrl+V in the tray: whatever is on the clipboard goes in through the same path as a drop:
    /// files copied in Explorer (kept by reference), files cut with Ctrl+X (added as Cut, moved when dragged
    /// out), screenshots and copied images (saved as PNG), links and text.
    /// </summary>
    private async void PasteFromClipboard()
    {
        if (_ingestDrop == null) return;
        if (!FilesTab) ShowTab("files", save: false);

        IDataObject? data = null;
        for (int attempt = 0; attempt < 4 && data == null; attempt++)
        {
            try { data = Clipboard.GetDataObject(); }
            catch (System.Runtime.InteropServices.COMException) { await Task.Delay(60); } // another app holds the clipboard
        }
        if (data == null || data.GetFormats().Length == 0)
        {
            ShowToast("The clipboard is empty", canUndo: false);
            return;
        }

        bool cut = IsCutOnClipboard(data);
        int before = _store.Items.Count, cutBefore = _store.Items.Count(i => i.IsCut);
        int added;
        try { added = await _ingestDrop(data, cut); }
        catch { added = 0; }

        if (added > 0)
        {
            string what = added == 1 ? "1 item" : $"{added} items";
            bool asCut = _store.Items.Count(i => i.IsCut) > cutBefore; // files in Temp & co. fall back to a copy
            ShowToast(asCut ? $"Pasted {what} as Cut" : $"Pasted {what}", canUndo: false);
        }
        else
        {
            bool files = data.GetDataPresent(DataFormats.FileDrop);
            ShowToast(files && _store.Items.Count == before ? "Already in the tray" : "Nothing Monstray can paste", canUndo: false);
        }
    }

    /// <summary>True when Explorer put the files on the clipboard with Ctrl+X ("Preferred DropEffect" = Move).</summary>
    internal static bool IsCutOnClipboard(IDataObject data)
    {
        try
        {
            if (!data.GetDataPresent(DataFormats.FileDrop) || !data.GetDataPresent("Preferred DropEffect")) return false;
            if (data.GetData("Preferred DropEffect") is MemoryStream ms && ms.Length >= 4)
            {
                var buf = new byte[4];
                ms.Position = 0;
                ms.Read(buf, 0, 4);
                return (BitConverter.ToInt32(buf, 0) & 2) != 0; // DROPEFFECT_MOVE
            }
        }
        catch { }
        return false;
    }

    private async void OnTrayDrop(object sender, DragEventArgs e)
    {
        SetDropHighlight(false);
        if (_ingestDrop == null || _isDraggingOut) return;
        e.Handled = true;
        try
        {
            bool shift = e.KeyStates.HasFlag(DragDropKeyStates.ShiftKey);
            await _ingestDrop(e.Data, shift);
        }
        catch { }
    }

    // =====================================================================================
    // Header / selection
    // =====================================================================================

    private void UpdateSelectionVisuals()
    {
        foreach (var iv in _visuals.Values)
        {
            ApplyVisualState(iv);
        }

        int selectedCount = _listBox.SelectedItems.Count;
        _selectionChip.Visibility = selectedCount > 0 && FilesTab ? Visibility.Visible : Visibility.Collapsed;
        // the header is tight: the item count makes room for the "n selected" chip, and the Timer tab has no count
        _headerCountText.Visibility = selectedCount > 0 || !FilesTab ? Visibility.Collapsed : Visibility.Visible;
        _selectionChipText.Text = $"{selectedCount} selected";
        Tip(_clearBtn, selectedCount > 0 ? "Remove selected" : "Clear tray (pinned items stay)");
        Tip(_dragAllBtn, selectedCount > 0 ? "Hold and drag the selection out" : "Hold and drag all files out");
    }

    public void UpdateMoveToggleButtonVisual(bool isPaused)
    {
        _toggleMoveBtn.Content = isPaused ? GlyphPlay : GlyphPause;
        string tip = isPaused ? "Resume pet" : "Pause pet";
        Tip(_toggleMoveBtn, tip);
        AutomationPropertiesHelper.SetName(_toggleMoveBtn, tip);
    }

    private Button CreateIconButton(string glyph, string tooltip, bool danger = false)
    {
        var btn = new Button
        {
            Content = glyph,
            Style = (Style)_styles[danger ? "PtIconButtonDanger" : "PtIconButton"]
        };
        Tip(btn, tooltip);
        AutomationPropertiesHelper.SetName(btn, tooltip);
        return btn;
    }

    private ToggleButton CreateSegButton(string glyph, string tooltip)
    {
        var btn = new ToggleButton
        {
            Content = glyph,
            Style = (Style)_styles["PtSegButton"]
        };
        Tip(btn, tooltip);
        AutomationPropertiesHelper.SetName(btn, tooltip);
        return btn;
    }

    // =====================================================================================
    // Keyboard
    // =====================================================================================

    private void OnDrawerKeyDown(object sender, KeyEventArgs e)
    {
        if (_tab == "notes" && e.Key != Key.Escape)
        {
            return;   // the note editor gets the keys
        }
        if (_tab == "timer" && e.Key != Key.Escape)
        {
            // Timer tab: Space starts / pauses, the file shortcuts do nothing here
            if (e.Key == Key.Space && Keyboard.Modifiers == ModifierKeys.None && _timerView != null)
            {
                _timerView.ToggleFromKeyboard();
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Escape)
        {
            if (_isAreaSelecting)
            {
                EndAreaSelection();
            }
            else if (_listBox.SelectedItems.Count > 0)
            {
                _listBox.UnselectAll();
            }
            else
            {
                AnimateClose();
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            var first = GetSelectedBasketItems().FirstOrDefault();
            if (first != null)
            {
                OpenItem(first);
                e.Handled = true;
            }
        }
        else if (e.Key is Key.Delete or Key.Back)
        {
            var selected = _visuals.Values.Where(v => v.Container.IsSelected).ToList();
            if (selected.Count > 0)
            {
                RemoveWithAnimation(selected);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.P && Keyboard.Modifiers == ModifierKeys.None)
        {
            var selected = GetSelectedBasketItems();
            if (selected.Count > 0)
            {
                bool pinAll = selected.Any(i => !i.IsPinned);
                _store.SetPinned(selected, pinAll);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _listBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control && _lastCleared.Count > 0)
        {
            Undo();
            e.Handled = true;
        }
    }

    // =====================================================================================
    // Marquee selection & drag-out
    // =====================================================================================

    public int SelectItemsIntersectingRect(Rect marqueeRect, bool additive = false)
    {
        UpdateLayout();
        if (!additive)
        {
            _listBox.UnselectAll();
        }

        int matched = 0;
        foreach (var obj in _listBox.Items)
        {
            if (obj is not ListBoxItem lbi) continue;
            Rect cardRect = GetCardBoundsInOverlay(lbi);
            if (!cardRect.IsEmpty && marqueeRect.IntersectsWith(cardRect))
            {
                lbi.IsSelected = true;
                matched++;
            }
        }

        UpdateSelectionVisuals();
        return matched;
    }

    private Rect GetCardBoundsInOverlay(ListBoxItem lbi)
    {
        if (!lbi.IsVisible || lbi.ActualWidth <= 0 || lbi.ActualHeight <= 0)
            return Rect.Empty;

        try
        {
            FrameworkElement target = (lbi.Content as FrameworkElement) ?? lbi;
            Point topLeft = target.TranslatePoint(new Point(0, 0), _overlayCanvas);
            return new Rect(topLeft.X, topLeft.Y, target.ActualWidth, target.ActualHeight);
        }
        catch
        {
            return Rect.Empty;
        }
    }

    private void OnListBoxPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_isListView) return;
        var sv = FindVisualChild<ScrollViewer>(_listBox);
        if (sv == null) return;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta * 0.6);
        e.Handled = true;
    }

    private void OnListBoxPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var sourceDep = e.OriginalSource as DependencyObject;

        if (FindVisualParent<Button>(sourceDep) != null ||
            FindVisualParent<ScrollBar>(sourceDep) != null)
        {
            _dragStartPoint = null;
            return;
        }

        var clickedItem = FindVisualParent<ListBoxItem>(sourceDep);

        bool clickedDirectlyOnCard = false;
        if (clickedItem != null && clickedItem.Content is FrameworkElement cardEl)
        {
            Point ptInCard = e.GetPosition(cardEl);
            clickedDirectlyOnCard = ptInCard.X >= 0 && ptInCard.Y >= 0 &&
                                    ptInCard.X <= cardEl.ActualWidth && ptInCard.Y <= cardEl.ActualHeight;
        }

        if (!clickedDirectlyOnCard)
        {
            _isAreaSelecting = true;
            _dragStartPoint = null;
            _areaSelectOrigin = e.GetPosition(_overlayCanvas);

            _initialSelectedBeforeMarquee.Clear();
            bool additive = (Keyboard.Modifiers & (ModifierKeys.Shift | ModifierKeys.Control)) != 0;
            if (additive)
            {
                foreach (var obj in _listBox.SelectedItems)
                {
                    if (obj is ListBoxItem selLbi)
                        _initialSelectedBeforeMarquee.Add(selLbi);
                }
            }
            else
            {
                _listBox.UnselectAll();
            }

            Canvas.SetLeft(_marqueeBorder, _areaSelectOrigin.X);
            Canvas.SetTop(_marqueeBorder, _areaSelectOrigin.Y);
            _marqueeBorder.Width = 0;
            _marqueeBorder.Height = 0;
            _marqueeBorder.Visibility = Visibility.Visible;

            _listBox.CaptureMouse();
            UpdateSelectionVisuals();
            e.Handled = true;
            return;
        }

        _isAreaSelecting = false;
        _dragStartPoint = e.GetPosition(_listBox);

        if (clickedItem != null && clickedItem.IsSelected &&
            _listBox.SelectedItems.Count > 1 &&
            (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == 0)
        {
            e.Handled = true;
        }
    }

    private void OnListBoxPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isAreaSelecting)
        {
            if (e.LeftButton != MouseButtonState.Pressed)
            {
                EndAreaSelection();
                return;
            }

            Point currentPt = e.GetPosition(_overlayCanvas);
            double x = Math.Min(_areaSelectOrigin.X, currentPt.X);
            double y = Math.Min(_areaSelectOrigin.Y, currentPt.Y);
            double w = Math.Abs(currentPt.X - _areaSelectOrigin.X);
            double h = Math.Abs(currentPt.Y - _areaSelectOrigin.Y);

            x = Math.Max(0, x);
            y = Math.Max(0, y);
            if (_overlayCanvas.ActualWidth > 0) w = Math.Min(w, _overlayCanvas.ActualWidth - x);
            if (_overlayCanvas.ActualHeight > 0) h = Math.Min(h, _overlayCanvas.ActualHeight - y);

            Canvas.SetLeft(_marqueeBorder, x);
            Canvas.SetTop(_marqueeBorder, y);
            _marqueeBorder.Width = Math.Max(0, w);
            _marqueeBorder.Height = Math.Max(0, h);

            var marqueeRect = new Rect(x, y, Math.Max(0, w), Math.Max(0, h));
            foreach (var obj in _listBox.Items)
            {
                if (obj is not ListBoxItem lbi) continue;
                Rect cardRect = GetCardBoundsInOverlay(lbi);
                bool intersects = !cardRect.IsEmpty && marqueeRect.IntersectsWith(cardRect);
                bool shouldSelect = intersects || _initialSelectedBeforeMarquee.Contains(lbi);
                if (lbi.IsSelected != shouldSelect)
                {
                    lbi.IsSelected = shouldSelect;
                }
            }

            UpdateSelectionVisuals();
            e.Handled = true;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed || !_dragStartPoint.HasValue || _isDraggingOut)
            return;

        var currentPos = e.GetPosition(_listBox);
        var delta = currentPos - _dragStartPoint.Value;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
        {
            return;
        }

        var selectedBasketItems = GetSelectedBasketItems();
        if (selectedBasketItems.Count == 0)
            return;

        _isDraggingOut = true;
        try
        {
            DragOutService.StartDragOut(_listBox, selectedBasketItems, _store);
        }
        finally
        {
            _isDraggingOut = false;
            _dragStartPoint = null;
            RebuildItems();
        }
    }

    private void OnDragAllPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !_dragStartPoint.HasValue || _isDraggingOut) return;
        var delta = e.GetPosition(this) - _dragStartPoint.Value;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        _isDraggingOut = true;
        try
        {
            var itemsToDrag = GetSelectedBasketItems();
            if (itemsToDrag.Count == 0) itemsToDrag = _store.Items.ToList();
            if (itemsToDrag.Count > 0) DragOutService.StartDragOut(this, itemsToDrag, _store);
        }
        finally
        {
            _isDraggingOut = false;
            _dragStartPoint = null;
            RebuildItems();
        }
    }

    private void OnListBoxPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isAreaSelecting)
        {
            EndAreaSelection();
            e.Handled = true;
        }
        _dragStartPoint = null;
    }

    private void EndAreaSelection()
    {
        _isAreaSelecting = false;
        _marqueeBorder.Visibility = Visibility.Collapsed;
        _initialSelectedBeforeMarquee.Clear();
        if (_listBox.IsMouseCaptured)
        {
            _listBox.ReleaseMouseCapture();
        }
        UpdateSelectionVisuals();
    }

    private List<BasketItem> GetSelectedBasketItems()
    {
        var selectedBasketItems = new List<BasketItem>();
        foreach (var obj in _listBox.SelectedItems)
        {
            if (obj is ListBoxItem lbi && lbi.Tag is BasketItem bi)
            {
                selectedBasketItems.Add(bi);
            }
        }
        return selectedBasketItems;
    }

    // =====================================================================================
    // Helpers
    // =====================================================================================

    private sealed record TypeCategory(string Ext, string Label, Brush BadgeBg, Brush BadgeFg, bool IsVideo);

    private static TypeCategory Categorize(string fileName)
    {
        string ext = Path.GetExtension(fileName).TrimStart('.').ToLowerInvariant();
        string label = string.IsNullOrEmpty(ext) ? "FILE" : (ext.Length > 4 ? ext[..4] : ext).ToUpperInvariant();
        (uint bg, uint fg) = ext switch
        {
            "png" or "jpg" or "jpeg" or "gif" or "bmp" or "webp" or "svg" or "tif" or "tiff" or "ico" or "heic" => (0x3D40_C8E0u, 0xFFA5_ECF7u),
            "pdf" => (0x3DFF_6961u, 0xFFFF_B4AEu),
            "fig" or "psd" or "ai" or "sketch" or "xd" => (0x42BF_5AF2u, 0xFFE3_C1FCu),
            "zip" or "rar" or "7z" or "tar" or "gz" => (0x33FF_D60Au, 0xFFFF_E566u),
            "mp4" or "mov" or "avi" or "mkv" or "webm" or "wmv" or "m4v" => (0x425E_9EFFu, 0xFFBB_D5FFu),
            "mp3" or "wav" or "flac" or "m4a" or "ogg" => (0x42FF_6FB5u, 0xFFFF_C2E0u),
            "doc" or "docx" or "xls" or "xlsx" or "ppt" or "pptx" or "csv" => (0x3D30_D158u, 0xFFA6_F0BCu),
            "exe" or "msi" => (0x33A1_A1AAu, 0xFFE5_E5EAu),
            _ => (0x2EE5_E5EAu, 0xFFF2_F2F7u)
        };
        bool isVideo = ext is "mp4" or "mov" or "avi" or "mkv" or "webm" or "wmv" or "m4v";
        return new TypeCategory(ext, label, B(bg), B(fg), isVideo);
    }

    /// <summary>Middle-truncates to fit a pixel width, keeping the extension visible.</summary>
    private string FitMiddle(string name, double maxWidth, double fontSize, FontWeight weight)
    {
        if (string.IsNullOrEmpty(name)) return name;
        var typeface = new Typeface(UiFont, FontStyles.Normal, weight, FontStretches.Normal);
        double ppd = 1.0;
        try { ppd = VisualTreeHelper.GetDpi(this).PixelsPerDip; } catch { }

        double Measure(string s) =>
            new FormattedText(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, fontSize, Brushes.White, ppd).WidthIncludingTrailingWhitespace;

        if (Measure(name) <= maxWidth) return name;

        int dot = name.LastIndexOf('.');
        string tail = dot > 0 ? name[Math.Max(0, dot - 3)..] : name[^Math.Min(4, name.Length)..];
        string head = name[..Math.Max(0, name.Length - tail.Length)];
        while (head.Length > 1 && Measure(head + "…" + tail) > maxWidth)
        {
            head = head[..^1];
        }
        while (Measure(head + "…" + tail) > maxWidth && tail.Length > 4)
        {
            tail = tail[1..];
        }
        return head + "…" + tail;
    }

    /// <summary>
    /// Attaches (or updates) a tooltip that closes the moment the pointer leaves the element or clicks,
    /// instead of lingering after mouse-leave.
    /// </summary>
    private static void Tip(FrameworkElement fe, string text, int initialDelayMs = 350)
    {
        if (fe.ToolTip is ToolTip existing)
        {
            existing.Content = text;
            return;
        }
        var tt = new ToolTip { Content = text };
        fe.ToolTip = tt;
        ToolTipService.SetInitialShowDelay(fe, initialDelayMs);
        ToolTipService.SetBetweenShowDelay(fe, 0);
        ToolTipService.SetShowDuration(fe, 8000);
        fe.MouseLeave += (_, _) => tt.IsOpen = false;
        fe.PreviewMouseDown += (_, _) => tt.IsOpen = false;
    }

    private static SolidColorBrush B(uint argb)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        b.Freeze();
        return b;
    }

    private static T? FindVisualParent<T>(DependencyObject? child) where T : DependencyObject
    {
        while (child != null)
        {
            if (child is T typed) return typed;
            child = child is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(child)
                : LogicalTreeHelper.GetParent(child);
        }
        return null;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed) return typed;
            var deeper = FindVisualChild<T>(child);
            if (deeper != null) return deeper;
        }
        return null;
    }

    private static class AutomationPropertiesHelper
    {
        public static void SetName(DependencyObject element, string name) =>
            System.Windows.Automation.AutomationProperties.SetName(element, name);
    }
}
