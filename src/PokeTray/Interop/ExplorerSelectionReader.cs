using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PokeTray.Interop;

/// <summary>
/// Reads the currently selected file paths from an active Windows Explorer window
/// (CabinetWClass / ExploreWClass) or Desktop (Progman / WorkerW) using Shell.Application COM automation.
/// Zero permanent memory overhead: COM objects are released immediately after querying.
/// </summary>
public static class ExplorerSelectionReader
{
    public static bool IsExplorerOrDesktopWindow(IntPtr hwnd, out bool isDesktop)
    {
        isDesktop = false;
        if (hwnd == IntPtr.Zero) return false;

        var sb = new StringBuilder(64);
        if (NativeMethods.GetClassName(hwnd, sb, sb.Capacity) <= 0)
            return false;

        string cls = sb.ToString();
        if (string.Equals(cls, "Progman", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase))
        {
            isDesktop = true;
            return true;
        }

        return string.Equals(cls, "CabinetWClass", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(cls, "ExploreWClass", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsTypingInEditControl(IntPtr foregroundHwnd)
    {
        if (foregroundHwnd == IntPtr.Zero) return false;
        uint threadId = NativeMethods.GetWindowThreadProcessId(foregroundHwnd, out _);
        if (threadId == 0) return false;

        var guiInfo = new NativeMethods.GUITHREADINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.GUITHREADINFO>()
        };

        if (!NativeMethods.GetGUIThreadInfo(threadId, ref guiInfo))
            return false;

        // GUI_CARETBLINKING = 0x00000001
        if (guiInfo.hwndCaret != IntPtr.Zero && (guiInfo.flags & 0x00000001) != 0)
            return true;

        if (guiInfo.hwndFocus != IntPtr.Zero)
        {
            var sb = new StringBuilder(64);
            if (NativeMethods.GetClassName(guiInfo.hwndFocus, sb, sb.Capacity) > 0)
            {
                string focusClass = sb.ToString();
                if (focusClass.Contains("Edit", StringComparison.OrdinalIgnoreCase) ||
                    focusClass.Contains("TextBox", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static List<string> GetSelectedFilesFromForegroundExplorer()
    {
        IntPtr fg = NativeMethods.GetForegroundWindow();
        return GetSelectedFilesFromWindow(fg);
    }

    public static List<string> GetSelectedFilesFromWindow(IntPtr targetHwnd)
    {
        var results = new List<string>();
        if (!IsExplorerOrDesktopWindow(targetHwnd, out bool isDesktop))
        {
            return results;
        }

        // Guard: if user is renaming a file or typing in address/search box, do not trigger!
        if (IsTypingInEditControl(targetHwnd))
        {
            return results;
        }

        object? shellObj = null;
        object? windowsObj = null;
        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return results;

            shellObj = Activator.CreateInstance(shellType);
            if (shellObj == null) return results;

            dynamic shell = shellObj;
            windowsObj = shell.Windows();
            if (windowsObj == null) return results;

            dynamic windows = windowsObj;
            int count = (int)windows.Count;

            string activeWindowTitle = string.Empty;
            if (!isDesktop)
            {
                var titleSb = new StringBuilder(260);
                if (NativeMethods.GetWindowText(targetHwnd, titleSb, titleSb.Capacity) > 0)
                {
                    activeWindowTitle = titleSb.ToString().Trim();
                }
            }

            List<string>? fallbackTabResults = null;

            for (int i = 0; i < count; i++)
            {
                object? winObj = null;
                object? docObj = null;
                object? itemsObj = null;
                try
                {
                    winObj = windows.Item(i);
                    if (winObj == null) continue;
                    dynamic win = winObj;

                    long winHwnd = 0;
                    try
                    {
                        winHwnd = Convert.ToInt64(win.HWND);
                    }
                    catch
                    {
                        continue;
                    }

                    if (!isDesktop && winHwnd != targetHwnd.ToInt64())
                        continue;

                    string locName = string.Empty;
                    try { locName = (win.LocationName as string)?.Trim() ?? string.Empty; } catch { }

                    bool isActiveTabMatch = isDesktop ||
                                            string.IsNullOrEmpty(activeWindowTitle) ||
                                            string.IsNullOrEmpty(locName) ||
                                            activeWindowTitle.StartsWith(locName, StringComparison.OrdinalIgnoreCase) ||
                                            activeWindowTitle.Contains(locName, StringComparison.OrdinalIgnoreCase);

                    docObj = win.Document;
                    if (docObj == null) continue;
                    dynamic doc = docObj;

                    itemsObj = doc.SelectedItems();
                    if (itemsObj == null) continue;
                    dynamic selectedItems = itemsObj;

                    int selCount = (int)selectedItems.Count;
                    var tabFiles = new List<string>();
                    for (int j = 0; j < selCount; j++)
                    {
                        object? folderItemObj = null;
                        try
                        {
                            folderItemObj = selectedItems.Item(j);
                            if (folderItemObj == null) continue;
                            dynamic folderItem = folderItemObj;
                            string? path = folderItem.Path as string;
                            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                            {
                                string fullPath = Path.GetFullPath(path);
                                if (!tabFiles.Exists(existing => string.Equals(existing, fullPath, StringComparison.OrdinalIgnoreCase)))
                                {
                                    tabFiles.Add(fullPath);
                                }
                            }
                        }
                        finally
                        {
                            if (folderItemObj != null && Marshal.IsComObject(folderItemObj))
                                Marshal.ReleaseComObject(folderItemObj);
                        }
                    }

                    if (tabFiles.Count > 0)
                    {
                        if (isActiveTabMatch)
                        {
                            results = tabFiles;
                            break;
                        }
                        fallbackTabResults ??= tabFiles;
                    }
                }
                catch
                {
                    // Ignore transient COM errors on closing tabs/windows
                }
                finally
                {
                    if (itemsObj != null && Marshal.IsComObject(itemsObj))
                        Marshal.ReleaseComObject(itemsObj);
                    if (docObj != null && Marshal.IsComObject(docObj))
                        Marshal.ReleaseComObject(docObj);
                    if (winObj != null && Marshal.IsComObject(winObj))
                        Marshal.ReleaseComObject(winObj);
                }
            }

            if (results.Count == 0 && fallbackTabResults != null)
            {
                results = fallbackTabResults;
            }
        }
        catch
        {
            // Ignore top-level COM failure
        }
        finally
        {
            if (windowsObj != null && Marshal.IsComObject(windowsObj))
                Marshal.ReleaseComObject(windowsObj);
            if (shellObj != null && Marshal.IsComObject(shellObj))
                Marshal.ReleaseComObject(shellObj);
        }

        return results;
    }
}
