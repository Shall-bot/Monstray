using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using PokeTray.Drop;

namespace PokeTray.Interop;

/// <summary>
/// An invisible (Alpha = 1/255) Topmost, NoActivate OLE Drop Target window that uses the EXACT same
/// window styles as PetWindow (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, NEVER WS_EX_TRANSPARENT) and a fixed
/// 280x280 UpdateLayeredWindow surface so WPF never has to reallocate the layered bitmap.
///
/// Why it captures inside OnQuickCatchDragEnter instead of waiting for OnDrop:
/// - During 'Drag + Press C', the user's physical finger is still holding down the left mouse button (VK_LBUTTON).
/// - Windows OLE32!DoDragDrop fires IDropTarget::DragEnter WHILE the mouse button is held down, passing the
///   exact same live IDataObject (e.Data) as OnDrop!
/// - By ingesting e.Data immediately inside OnQuickCatchDragEnter and then sending VK_ESCAPE, we capture
///   files/images/links from File Explorer, Google Chrome, and Figma instantaneously without fighting physical mouse state!
/// </summary>
internal sealed class QuickCatchDropWindow : Window
{
    private const int CatchBoxSizePx = 280;
    private const int OffScreenCoord = -3200;

    private readonly IngestService _ingest;
    private readonly Action<int, bool> _onQuickCatchTriggered;
    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _activeCaptureHwnd = IntPtr.Zero;

    private bool _isIntercepting;
    private bool _dragEntered;
    private bool _capturedInSession;
    private bool _captureInProgress;
    private bool _activeShiftPressed;
    private TaskCompletionSource<int>? _dropTcs;

    public IntPtr Hwnd => _hwnd;
    public string LastStatus { get; private set; } = "Parked";

    public QuickCatchDropWindow(IngestService ingest, Action<int, bool> onQuickCatchTriggered)
    {
        _ingest = ingest;
        _onQuickCatchTriggered = onQuickCatchTriggered;

        Title = "PokéTray QuickCatch Interceptor";
        Width = CatchBoxSizePx;
        Height = CatchBoxSizePx;
        Left = 0;
        Top = 0;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        AllowDrop = true;

        var grid = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))
        };
        Content = grid;

        SourceInitialized += OnSourceInitialized;
        DragEnter += OnQuickCatchDragEnter;
        DragOver += OnQuickCatchDragOver;
        Drop += OnQuickCatchDrop;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        var helper = new WindowInteropHelper(this);
        _hwnd = helper.EnsureHandle();
        long exStyle = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        exStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        exStyle &= ~NativeMethods.WS_EX_TRANSPARENT;
        NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(exStyle));
    }

    public void EnsureInitialized()
    {
        if (!IsLoaded)
        {
            Show();
            UpdateLayout();
            // Flush WPF Render priority synchronously while on-screen at (0,0) so UpdateLayeredWindow uploads the 280x280 bitmap once!
            Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
            ParkIdle();
        }
    }

    public void ParkIdle()
    {
        _isIntercepting = false;
        Left = OffScreenCoord;
        Top = OffScreenCoord;
        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                OffScreenCoord,
                OffScreenCoord,
                CatchBoxSizePx,
                CatchBoxSizePx,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        }
    }

    private void ActivateSolidAtCursor(NativeMethods.POINT cursorPt)
    {
        double dpiX = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double dpiY = VisualTreeHelper.GetDpi(this).DpiScaleY;
        if (dpiX <= 0) dpiX = 1.0;
        if (dpiY <= 0) dpiY = 1.0;

        int leftPx = cursorPt.X - (CatchBoxSizePx / 2);
        int topPx = cursorPt.Y - (CatchBoxSizePx / 2);

        Width = CatchBoxSizePx / dpiX;
        Height = CatchBoxSizePx / dpiY;
        Left = leftPx / dpiX;
        Top = topPx / dpiY;
        UpdateLayout();

        if (_hwnd != IntPtr.Zero)
        {
            NativeMethods.SetWindowPos(
                _hwnd,
                NativeMethods.HWND_TOPMOST,
                leftPx,
                topPx,
                CatchBoxSizePx,
                CatchBoxSizePx,
                NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
        }

        // Flush WPF Render priority synchronously so the layered surface is 100% live before hit-testing
        Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
    }

    private static IntPtr GetActiveMouseCaptureHwnd()
    {
        var guiInfo = new NativeMethods.GUITHREADINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.GUITHREADINFO>()
        };
        if (NativeMethods.GetGUIThreadInfo(0, ref guiInfo) && guiInfo.hwndCapture != IntPtr.Zero)
        {
            return guiInfo.hwndCapture;
        }

        IntPtr fg = NativeMethods.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            uint tid = NativeMethods.GetWindowThreadProcessId(fg, out _);
            if (tid != 0 && NativeMethods.GetGUIThreadInfo(tid, ref guiInfo) && guiInfo.hwndCapture != IntPtr.Zero)
            {
                return guiInfo.hwndCapture;
            }
        }
        return IntPtr.Zero;
    }

    public async Task<(int AddedCount, bool OleDragDetected)> InterceptActiveDragAtCursorAsync(
        NativeMethods.POINT cursorPt,
        bool shiftPressed)
    {
        EnsureInitialized();

        _isIntercepting = true;
        _dragEntered = false;
        _capturedInSession = false;
        _captureInProgress = false;
        _activeShiftPressed = shiftPressed;
        var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        _dropTcs = tcs;

        try
        {
            // Step 1: Nudge cursor +6px while source window (Explorer/Chrome/Figma) is still directly under the cursor.
            // If the user clicked-and-held on a file/image and pressed 'C' before moving 4px (SM_CXDRAG),
            // this 6px nudge kicks off DoDragDrop on the exact item under the cursor!
            NativeMethods.SetPhysicalCursorPos(cursorPt.X + 6, cursorPt.Y);
            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_MOVE, 6, 0, 0, UIntPtr.Zero);
            await Task.Delay(14);

            _activeCaptureHwnd = GetActiveMouseCaptureHwnd();

            // Step 2: Move this invisible AllowDrop window (280x280) centered directly under the cursor
            ActivateSolidAtCursor(cursorPt);
            await Task.Delay(10);

            IntPtr hitHwnd = NativeMethods.WindowFromPoint(cursorPt);

            // Step 3: Move cursor -6px back to original point AND notify OLE capture window so OLE32!DoDragDrop
            // calls WindowFromPoint(cursorPt), hits QuickCatchDropWindow, and fires OnQuickCatchDragEnter!
            NativeMethods.SetPhysicalCursorPos(cursorPt.X, cursorPt.Y);
            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_MOVE, unchecked((int)-6), 0, 0, UIntPtr.Zero);
            if (_activeCaptureHwnd != IntPtr.Zero)
            {
                int wParam = NativeMethods.MK_LBUTTON | (shiftPressed ? NativeMethods.MK_SHIFT : 0);
                NativeMethods.PostMessage(_activeCaptureHwnd, NativeMethods.WM_MOUSEMOVE, new IntPtr(wParam), IntPtr.Zero);
            }
            await Task.Delay(22);

            if (!_dragEntered && !_capturedInSession)
            {
                _activeCaptureHwnd = GetActiveMouseCaptureHwnd();
                NativeMethods.SetPhysicalCursorPos(cursorPt.X + 3, cursorPt.Y + 3);
                NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_MOVE, 3, 3, 0, UIntPtr.Zero);
                if (_activeCaptureHwnd != IntPtr.Zero)
                {
                    int wParam = NativeMethods.MK_LBUTTON | (shiftPressed ? NativeMethods.MK_SHIFT : 0);
                    NativeMethods.PostMessage(_activeCaptureHwnd, NativeMethods.WM_MOUSEMOVE, new IntPtr(wParam), IntPtr.Zero);
                }
                await Task.Delay(18);
                NativeMethods.SetPhysicalCursorPos(cursorPt.X, cursorPt.Y);
                NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_MOVE, unchecked((int)-3), unchecked((int)-3), 0, UIntPtr.Zero);
                await Task.Delay(22);
            }

            if (_dragEntered || _captureInProgress)
            {
                // Wait for the async ingest started inside OnQuickCatchDragEnter / OnQuickCatchDragOver to complete
                await Task.WhenAny(tcs.Task, Task.Delay(1500));
            }

            int resultCount = tcs.Task.IsCompleted ? await tcs.Task : 0;
            LastStatus = $"OLE(hit={hitHwnd == _hwnd}, cap={_activeCaptureHwnd}, dragEntered={_dragEntered}, captured={_capturedInSession}, count={resultCount})";
            return (resultCount, _dragEntered);
        }
        finally
        {
            ParkIdle();
        }
    }

    private async void OnQuickCatchDragEnter(object sender, DragEventArgs e)
    {
        await TryCaptureFromDragEventAsync(e);
    }

    private async void OnQuickCatchDragOver(object sender, DragEventArgs e)
    {
        await TryCaptureFromDragEventAsync(e);
    }

    private async void OnQuickCatchDrop(object sender, DragEventArgs e)
    {
        await TryCaptureFromDragEventAsync(e);
    }

    private async Task TryCaptureFromDragEventAsync(DragEventArgs e)
    {
        if (!_isIntercepting) return;

        _dragEntered = true;
        bool canCut = _ingest.CanCutFromDataObject(e.Data, _activeShiftPressed);
        e.Effects = canCut ? (DragDropEffects.Move | DragDropEffects.Copy) : DragDropEffects.Copy;
        e.Handled = true;

        if (_capturedInSession || _captureInProgress) return;
        _captureInProgress = true;

        try
        {
            // Ingest e.Data IMMEDIATELY while inside the active OLE drag event (before first await, all COM formats are read synchronously!)
            int added = await _ingest.IngestDropAsync(e.Data, _activeShiftPressed);
            if (added > 0)
            {
                _capturedInSession = true;
                // Cancel the active OLE drag loop cleanly via Escape while still over QuickCatchDropWindow
                NativeMethods.keybd_event((byte)NativeMethods.VK_ESCAPE, 0, 0, UIntPtr.Zero);
                NativeMethods.keybd_event((byte)NativeMethods.VK_ESCAPE, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
                NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                ParkIdle();

                _onQuickCatchTriggered(added, canCut);
                _dropTcs?.TrySetResult(added);
            }
            else
            {
                _captureInProgress = false;
            }
        }
        catch
        {
            _captureInProgress = false;
        }
    }
}
