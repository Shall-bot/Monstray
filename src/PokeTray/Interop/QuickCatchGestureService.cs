using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using PokeTray.Drop;

namespace PokeTray.Interop;

/// <summary>
/// Implements Sal's Universal Drag + Press 'C' Quick-Catch shortcut across File Explorer, Google Chrome, Figma, and Desktop:
/// 1. User drags file(s), image(s), link(s), or layer(s) (Left Mouse Button is held down).
/// 2. User presses 'C' to catch a copy, or 'X' to catch it as a Cut, like Ctrl+X (moved when dragged out).
/// 3. The 'C' keystroke is swallowed ONLY while Left Mouse Button is held down so:
///    - File Explorer does NOT type-ahead jump to a file starting with 'C'.
///    - Figma does NOT switch to the Comment tool ('C').
/// 4. Phase 1 (Universal OLE DragEnter Capture):
///    - Invisible QuickCatchDropWindow expands under cursor and ingests e.Data IMMEDIATELY inside OnQuickCatchDragEnter
///      (since OLE DragEnter fires while the mouse button is still physically held down!).
/// 5. Phase 2 (Figma Canvas Layer Drag Fallback):
///    - If dragging a layer directly on the Figma WebGL canvas (where no Windows OLE drag is active),
///      releases the drag, triggers Figma's native 'Copy as PNG' (Ctrl+Shift+C), undoes the canvas move (Ctrl+Z),
///      and ingests the lossless PNG from the clipboard!
/// 6. Phase 3 (Explorer Active-Tab & Ctrl+C Fallback):
///    - If the user clicked-and-held a file in Explorer or highlighted content in Chrome without entering an OLE drag,
///      captures via active-tab ExplorerSelectionReader or Ctrl+C clipboard diff.
/// </summary>
public sealed class QuickCatchGestureService : IDisposable
{
    private readonly IngestService _ingest;
    private readonly Action<int, bool> _onQuickCatchTriggered;
    private readonly Dispatcher _dispatcher;
    private readonly NativeMethods.LowLevelKeyboardProc _kbdProc;
    private readonly QuickCatchDropWindow _dropWindow;

    private IntPtr _kbdHookId = IntPtr.Zero;
    private bool _isCHeld; // C or V is held (one trigger per key press)
    private bool _isInternalKeyInjection;
    private bool _disposed;

    public string LastDebugTrace { get; private set; } = "Init";

    internal QuickCatchGestureService(
        IngestService ingest,
        Action<int, bool> onQuickCatchTriggered)
    {
        _ingest = ingest;
        _onQuickCatchTriggered = onQuickCatchTriggered;
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _kbdProc = KeyboardHookCallback;

        _dropWindow = new QuickCatchDropWindow(_ingest, _onQuickCatchTriggered);
        _dropWindow.EnsureInitialized();

        InstallKeyboardHook();
    }

    private void InstallKeyboardHook()
    {
        _kbdHookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _kbdProc, IntPtr.Zero, 0);
        if (_kbdHookId == IntPtr.Zero)
        {
            IntPtr hUser32 = NativeMethods.GetModuleHandle("user32.dll");
            _kbdHookId = NativeMethods.SetWindowsHookEx(NativeMethods.WH_KEYBOARD_LL, _kbdProc, hUser32, 0);
        }
        LastDebugTrace = $"KbdHookInstalled(id={_kbdHookId})";
    }

    internal void SimulateDragAndPressC(NativeMethods.POINT cursorPt)
    {
        var kbdUp = new NativeMethods.KBDLLHOOKSTRUCT { vkCode = (uint)NativeMethods.VK_C };
        IntPtr pKbd = Marshal.AllocHGlobal(Marshal.SizeOf<NativeMethods.KBDLLHOOKSTRUCT>());
        try
        {
            NativeMethods.SetCursorPos(cursorPt.X, cursorPt.Y);
            TriggerDragPressCInternal(cursorPt, forceSimulateLButtonDown: true, isCut: false);
            Marshal.StructureToPtr(kbdUp, pKbd, false);
            KeyboardHookCallback(0, new IntPtr(NativeMethods.WM_KEYUP), pKbd);
        }
        finally
        {
            Marshal.FreeHGlobal(pKbd);
        }
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && !_isInternalKeyInjection)
        {
            int msg = wParam.ToInt32();
            int vkCode = Marshal.ReadInt32(lParam);

            // Drag + C = catch a copy, Drag + X = catch as Cut
            if (vkCode == NativeMethods.VK_C || vkCode == NativeMethods.VK_X)
            {
                if (msg == NativeMethods.WM_KEYDOWN)
                {
                    bool lButtonDown = IsLeftMouseButtonDown();
                    bool modsOk = AreDisallowedModifiersReleased();
                    if (lButtonDown && modsOk)
                    {
                        if (!_isCHeld)
                        {
                            _isCHeld = true;
                            if (!NativeMethods.GetPhysicalCursorPos(out var pt))
                                NativeMethods.GetCursorPos(out pt);

                            TriggerDragPressCInternal(pt, forceSimulateLButtonDown: false, isCut: vkCode == NativeMethods.VK_X);
                        }

                        // Swallow the key while LButton is held so Explorer never jumps the selection to 'C'/'X'
                        // files and Figma never switches to the Comment ('C') tool during a drag.
                        return new IntPtr(1);
                    }
                }
                else if (msg == NativeMethods.WM_KEYUP || msg == NativeMethods.WM_SYSKEYUP)
                {
                    _isCHeld = false;
                }
            }
        }

        return NativeMethods.CallNextHookEx(_kbdHookId, nCode, wParam, lParam);
    }

    private void TriggerDragPressCInternal(NativeMethods.POINT cursorPt, bool forceSimulateLButtonDown, bool isCut)
    {
        // "shiftPressed" is the ingest pipeline's Cut flag; Quick-Catch now sets it from the key (V), not Shift.
        bool shiftPressed = isCut;
        IntPtr targetHwnd = NativeMethods.GetForegroundWindow();
        LastDebugTrace = $"DragPressC_Triggered(X={cursorPt.X}, Y={cursorPt.Y}, shift={shiftPressed})";

        _ = _dispatcher.InvokeAsync(async () =>
        {
            try
            {
                if (!forceSimulateLButtonDown)
                {
                    // Phase 1: Intercept active OLE DoDragDrop directly under cursor via QuickCatchDropWindow.OnQuickCatchDragEnter
                    // Works for File Explorer, Google Chrome, Figma (Export/Plugin), Desktop, etc.
                    var (oleAdded, oleDetected) = await _dropWindow.InterceptActiveDragAtCursorAsync(cursorPt, shiftPressed);
                    LogTrace($"Phase1_OLE: added={oleAdded}, detected={oleDetected}, status={_dropWindow.LastStatus}");
                    if (oleAdded > 0)
                    {
                        LastDebugTrace = $"OLE_Intercept(added={oleAdded}, status={_dropWindow.LastStatus})";
                        return;
                    }

                    // Phase 2: If foreground window is Figma (canvas layer drag where no Windows OLE drag is active),
                    // use Figma's native 'Copy as PNG' (Ctrl+Shift+C) + Undo move (Ctrl+Z)
                    if (IsFigmaWindow(targetHwnd))
                    {
                        int figmaAdded = await TryCaptureFromFigmaCanvasAsync();
                        LogTrace($"Phase2_Figma: added={figmaAdded}");
                        if (figmaAdded > 0)
                        {
                            LastDebugTrace = $"FigmaCanvasCapture(added={figmaAdded})";
                            return;
                        }
                    }

                    // Phase 3: If foreground window is File Explorer or Desktop (e.g. user clicked-and-held without moving 4px yet),
                    // read active-tab selection directly and cancel drag loop with Escape
                    if (ExplorerSelectionReader.IsExplorerOrDesktopWindow(targetHwnd, out _))
                    {
                        int explorerAdded = await ExecuteQuickCatchAsync(targetHwnd, shiftPressed, allowClipboardFallback: false);
                        LogTrace($"Phase3_ExplorerActiveTab: added={explorerAdded}");
                        if (explorerAdded > 0)
                        {
                            NativeMethods.keybd_event((byte)NativeMethods.VK_ESCAPE, 0, 0, UIntPtr.Zero);
                            NativeMethods.keybd_event((byte)NativeMethods.VK_ESCAPE, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
                            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
                            return;
                        }
                    }

                    // Phase 4: Universal Ctrl+C clipboard fallback (for Chrome selection, non-OLE elements, etc.)
                    int ctrlCAdded = await TryCaptureViaCtrlCFallbackAsync(targetHwnd, shiftPressed);
                    LogTrace($"Phase4_CtrlCFallback: added={ctrlCAdded}");
                    if (ctrlCAdded > 0)
                    {
                        LastDebugTrace = $"CtrlCFallback(added={ctrlCAdded})";
                        return;
                    }
                }

                // Phase 5: Fallback for headless simulation (--full-test)
                int fallbackAdded = await ExecuteQuickCatchAsync(targetHwnd, shiftPressed, allowClipboardFallback: forceSimulateLButtonDown);
                if (fallbackAdded > 0 && !forceSimulateLButtonDown)
                {
                    NativeMethods.keybd_event((byte)NativeMethods.VK_ESCAPE, 0, 0, UIntPtr.Zero);
                    NativeMethods.keybd_event((byte)NativeMethods.VK_ESCAPE, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
                }
            }
            catch (Exception ex)
            {
                LastDebugTrace = $"Error: {ex.Message}";
                LogTrace($"Exception: {ex}");
            }
        });
    }

    private async Task<int> TryCaptureFromFigmaCanvasAsync()
    {
        try
        {
            _isInternalKeyInjection = true;

            // 1. Release left mouse button so Figma ends the canvas drag and keeps the dragged node selected
            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(30);

            uint seqBefore = NativeMethods.GetClipboardSequenceNumber();

            // 2. Send Ctrl + Shift + C (Figma's built-in "Copy as PNG" shortcut)
            NativeMethods.keybd_event((byte)NativeMethods.VK_CONTROL, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_SHIFT, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_C, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_C, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_SHIFT, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_CONTROL, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);

            // 3. Wait up to 750ms for Figma to render and copy the PNG into the Windows Clipboard
            bool clipboardUpdated = false;
            for (int i = 0; i < 30; i++)
            {
                await Task.Delay(25);
                if (NativeMethods.GetClipboardSequenceNumber() != seqBefore)
                {
                    clipboardUpdated = true;
                    break;
                }
            }

            // 4. Send Ctrl + Z so the layer dragged on the Figma canvas snaps back to its original position
            NativeMethods.keybd_event((byte)NativeMethods.VK_CONTROL, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_Z, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_Z, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_CONTROL, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);

            if (!clipboardUpdated) return 0;

            await Task.Delay(20);
            IDataObject? clipData = Clipboard.GetDataObject();
            if (clipData == null) return 0;

            int added = await _ingest.IngestDropAsync(clipData, shiftPressed: false);
            if (added > 0)
            {
                _onQuickCatchTriggered(added, false);
            }
            return added;
        }
        catch
        {
            return 0;
        }
        finally
        {
            _isInternalKeyInjection = false;
        }
    }

    private async Task<int> TryCaptureViaCtrlCFallbackAsync(IntPtr targetHwnd, bool shiftPressed)
    {
        try
        {
            if (ExplorerSelectionReader.IsTypingInEditControl(targetHwnd))
                return 0;

            _isInternalKeyInjection = true;

            // Cancel any pending drag loop and release LButton while keeping item selected
            NativeMethods.keybd_event((byte)NativeMethods.VK_ESCAPE, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_ESCAPE, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
            NativeMethods.mouse_event(NativeMethods.MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            await Task.Delay(35);

            uint seqBefore = NativeMethods.GetClipboardSequenceNumber();

            // Send Ctrl + C to the active window (Explorer active tab, Chrome selection, etc.)
            NativeMethods.keybd_event((byte)NativeMethods.VK_CONTROL, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_C, 0, 0, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_C, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
            NativeMethods.keybd_event((byte)NativeMethods.VK_CONTROL, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);

            bool updated = false;
            for (int i = 0; i < 14; i++)
            {
                await Task.Delay(20);
                if (NativeMethods.GetClipboardSequenceNumber() != seqBefore)
                {
                    updated = true;
                    break;
                }
            }

            if (!updated) return 0;

            IDataObject? clipData = Clipboard.GetDataObject();
            if (clipData == null) return 0;

            bool isCut = _ingest.CanCutFromDataObject(clipData, shiftPressed);
            int added = await _ingest.IngestDropAsync(clipData, shiftPressed);
            if (added > 0)
            {
                _onQuickCatchTriggered(added, isCut);
            }
            return added;
        }
        catch
        {
            return 0;
        }
        finally
        {
            _isInternalKeyInjection = false;
        }
    }

    private static bool IsFigmaWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            var sb = new StringBuilder(260);
            if (NativeMethods.GetWindowText(hwnd, sb, sb.Capacity) > 0)
            {
                string title = sb.ToString();
                if (title.Contains("Figma", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid != 0)
            {
                using var proc = Process.GetProcessById((int)pid);
                if (string.Equals(proc.ProcessName, "Figma", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    private static void LogTrace(string message)
    {
        try
        {
            string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PokeTray");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, "quickcatch_trace.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}\r\n");
        }
        catch { }
    }

    private static bool IsLeftMouseButtonDown()
    {
        return (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LBUTTON) & 0x8000) != 0;
    }

    private static bool AreDisallowedModifiersReleased()
    {
        bool ctrlDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_CONTROL) & 0x8000) != 0;
        bool altDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_MENU) & 0x8000) != 0;
        bool lwinDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_LWIN) & 0x8000) != 0;
        bool rwinDown = (NativeMethods.GetAsyncKeyState(NativeMethods.VK_RWIN) & 0x8000) != 0;
        return !ctrlDown && !altDown && !lwinDown && !rwinDown;
    }

    public async Task<int> ExecuteQuickCatchForFilesAsync(IReadOnlyList<string> selectedFiles, bool shiftPressed)
    {
        if (selectedFiles == null || selectedFiles.Count == 0)
            return 0;

        string[] arr = new string[selectedFiles.Count];
        for (int i = 0; i < selectedFiles.Count; i++) arr[i] = selectedFiles[i];

        var dataObj = new DataObject(DataFormats.FileDrop, arr);
        bool isCut = _ingest.CanCutFromDataObject(dataObj, shiftPressed);
        int count = await _ingest.IngestDropAsync(dataObj, shiftPressed);
        if (count > 0)
        {
            _onQuickCatchTriggered(count, isCut);
        }
        return count;
    }

    private async Task<int> ExecuteQuickCatchAsync(IntPtr targetHwnd, bool shiftPressed, bool allowClipboardFallback)
    {
        try
        {
            var selectedFiles = ExplorerSelectionReader.GetSelectedFilesFromWindow(targetHwnd);
            if (selectedFiles.Count > 0)
            {
                LastDebugTrace = $"ExplorerSelected={selectedFiles.Count}";
                return await ExecuteQuickCatchForFilesAsync(selectedFiles, shiftPressed);
            }

            if (allowClipboardFallback && Clipboard.ContainsFileDropList())
            {
                var clipList = Clipboard.GetFileDropList();
                if (clipList.Count > 0)
                {
                    var files = new List<string>(clipList.Count);
                    foreach (string? f in clipList)
                    {
                        if (!string.IsNullOrWhiteSpace(f)) files.Add(f);
                    }
                    LastDebugTrace = $"ClipboardFallback={files.Count}";
                    return await ExecuteQuickCatchForFilesAsync(files, shiftPressed);
                }
            }
            LastDebugTrace = $"NoExplorerFiles(fg={targetHwnd})";
            return 0;
        }
        catch (Exception ex)
        {
            LastDebugTrace = $"Error: {ex.Message}";
            return 0;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_kbdHookId != IntPtr.Zero)
        {
            NativeMethods.UnhookWindowsHookEx(_kbdHookId);
            _kbdHookId = IntPtr.Zero;
        }
        try
        {
            _dropWindow.Close();
        }
        catch { }
    }
}
