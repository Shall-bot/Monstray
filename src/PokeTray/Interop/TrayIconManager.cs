using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using PokeTray.Basket;
using PokeTray.Interop;

namespace PokeTray.Interop;

/// <summary>
/// Pure Win32 Shell_NotifyIconW wrapper so we never load System.Windows.Forms.
/// Saves ~6-10 MB of assembly working set.
/// </summary>
public sealed class TrayIconManager : IDisposable
{
    private const uint TrayId = 1001;
    private readonly HwndSource _hwndSource;
    private readonly IntPtr _customIconHandle;
    private readonly Action _onToggleDrawer;
    private readonly Action<bool> _onTogglePause;
    private readonly Action _onClearAll;
    private readonly Action _onQuit;
    private readonly Action? _onShowContextMenu;
    private bool _isPaused;
    private bool _disposed;

    public TrayIconManager(
        Window ownerWindow,
        Action onToggleDrawer,
        Action<bool> onTogglePause,
        Action onClearAll,
        Action onQuit,
        Action? onShowContextMenu = null)
    {
        _onToggleDrawer = onToggleDrawer;
        _onTogglePause = onTogglePause;
        _onClearAll = onClearAll;
        _onQuit = onQuit;
        _onShowContextMenu = onShowContextMenu;

        var helper = new WindowInteropHelper(ownerWindow);
        IntPtr hwnd = helper.EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(hwnd) ?? throw new InvalidOperationException("Failed to get HwndSource");
        _hwndSource.AddHook(WndProc);

        _customIconHandle = PokeBallIconGenerator.CreateHIcon(scale: 2);

        var data = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = hwnd,
            uID = TrayId,
            uFlags = NativeMethods.NIF_MESSAGE | NativeMethods.NIF_ICON | NativeMethods.NIF_TIP,
            uCallbackMessage = NativeMethods.WM_TRAYICON,
            hIcon = _customIconHandle,
            szTip = "PokéTray - Keranjang File Sementara (Klik untuk buka laci)"
        };

        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_ADD, ref data);
    }

    public void UpdateTooltip(int itemCount)
    {
        if (_disposed) return;
        var data = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwndSource.Handle,
            uID = TrayId,
            uFlags = NativeMethods.NIF_TIP,
            szTip = $"PokéTray ({itemCount} item) - Klik untuk buka laci"
        };
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_MODIFY, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_TRAYICON)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg == NativeMethods.WM_LBUTTONUP)
            {
                _onToggleDrawer();
                handled = true;
            }
            else if (mouseMsg == NativeMethods.WM_RBUTTONUP)
            {
                if (_onShowContextMenu != null)
                {
                    _onShowContextMenu();
                }
                else
                {
                    ShowContextMenu();
                }
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        var menu = Ui.MenuTheme.CreateMenu();

        menu.Items.Add(Ui.MenuTheme.Item(Ui.MenuTheme.GlyphTray, "Buka tray", null, _onToggleDrawer));
        menu.Items.Add(Ui.MenuTheme.Item(_isPaused ? Ui.MenuTheme.GlyphPlay : Ui.MenuTheme.GlyphPause,
            _isPaused ? "Jalankan pet" : "Diamkan pet", null, () =>
            {
                _isPaused = !_isPaused;
                _onTogglePause(_isPaused);
            }));
        menu.Items.Add(Ui.MenuTheme.Toggle(Ui.MenuTheme.GlyphPower, "Jalan saat Windows nyala",
            StartupManager.IsAutoStartEnabled(), on => StartupManager.SetAutoStart(on)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Ui.MenuTheme.Item(Ui.MenuTheme.GlyphClear, "Kosongkan tray", null, _onClearAll));
        menu.Items.Add(new Separator());
        menu.Items.Add(Ui.MenuTheme.Item(Ui.MenuTheme.GlyphExit, "Keluar (hapus sesi sementara)", null, _onQuit));

        menu.IsOpen = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var data = new NativeMethods.NOTIFYICONDATAW
        {
            cbSize = Marshal.SizeOf<NativeMethods.NOTIFYICONDATAW>(),
            hWnd = _hwndSource.Handle,
            uID = TrayId
        };
        NativeMethods.Shell_NotifyIconW(NativeMethods.NIM_DELETE, ref data);
        _hwndSource.RemoveHook(WndProc);
        if (_customIconHandle != IntPtr.Zero)
        {
            PokeBallIconGenerator.DestroyIcon(_customIconHandle);
        }
    }
}
