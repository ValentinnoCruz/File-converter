using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace RadialConvert.Core.Services;

public class ExplorerService
{
    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT Point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hWnd, uint gaFlags);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hwndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    private const uint GA_ROOT = 2;

    private static readonly Guid SID_STopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid IID_IShellBrowser = new("000214E2-0000-0000-C000-000000000046");

    [ComImport]
    [Guid("6D5140C1-7436-11CE-8034-00AA006009FA")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProviderCom
    {
        [PreserveSig]
        int QueryService(ref Guid guidService, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? ppvObject);
    }

    [ComImport]
    [Guid("000214E2-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowserCom
    {
        [PreserveSig]
        int GetWindow(out IntPtr phwnd);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    private static int _cachedExplorerPid = -1;
    private static DateTime _lastPidCheck = DateTime.MinValue;

    public static bool IsExplorerProcess(uint pid)
    {
        if (pid == 0) return false;
        if (_cachedExplorerPid > 0 && pid == (uint)_cachedExplorerPid && (DateTime.UtcNow - _lastPidCheck).TotalSeconds < 30)
        {
            return true;
        }

        try
        {
            using var proc = Process.GetProcessById((int)pid);
            bool isExp = string.Equals(proc.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase);
            if (isExp)
            {
                _cachedExplorerPid = (int)pid;
                _lastPidCheck = DateTime.UtcNow;
            }
            return isExp;
        }
        catch { return false; }
    }

    /// <summary>
    /// Fast, low-level-hook-safe check (no COM, no blocking calls) to determine whether
    /// the screen point is over a File Explorer window or the Windows Desktop.
    /// </summary>
    public bool IsExplorerOrDesktopPointFast(POINT pt, out IntPtr explorerRootHwnd, out bool isDesktop)
    {
        explorerRootHwnd = IntPtr.Zero;
        isDesktop = false;

        try
        {
            IntPtr hwndUnderPoint = WindowFromPoint(pt);
            if (hwndUnderPoint == IntPtr.Zero) return false;

            IntPtr rootHwnd = GetAncestor(hwndUnderPoint, GA_ROOT);
            if (rootHwnd == IntPtr.Zero) rootHwnd = hwndUnderPoint;

            string rootClass = GetWindowClassName(rootHwnd);
            string childClass = GetWindowClassName(hwndUnderPoint);

            if (rootClass is "CabinetWClass" or "ExploreWClass")
            {
                explorerRootHwnd = rootHwnd;
                return true;
            }

            if (rootClass is "Progman" or "WorkerW")
            {
                // Avoid matching taskbar or random WorkerW overlays unless it's desktop view
                if (childClass is "SHELLDLL_DefView" or "SysListView32" or "FolderView" or "WorkerW" or "Progman" or "")
                {
                    explorerRootHwnd = rootHwnd;
                    isDesktop = true;
                    return true;
                }
            }

            if (childClass is "SHELLDLL_DefView" or "DirectUIHWND" or "SysListView32" or "XamlWidgetHostInputSinkWindow" or "XamlExplorerHostIslandWindow")
            {
                GetWindowThreadProcessId(hwndUnderPoint, out uint childPid);
                if (childPid > 0 && IsExplorerProcess(childPid))
                {
                    if (rootClass is "Progman" or "WorkerW")
                    {
                        isDesktop = true;
                    }
                    explorerRootHwnd = rootHwnd;
                    return true;
                }
            }

            // During Explorer OLE drag, WindowFromPoint may hit SysDragImage or another explorer.exe overlay
            if (rootClass is "SysDragImage" or "DragContextWindow")
            {
                IntPtr fg = GetForegroundWindow();
                string fgClass = GetWindowClassName(fg);
                if (fgClass is "CabinetWClass" or "ExploreWClass")
                {
                    explorerRootHwnd = fg;
                    return true;
                }
                if (fgClass is "Progman" or "WorkerW")
                {
                    explorerRootHwnd = fg;
                    isDesktop = true;
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    public bool IsExplorerOrDesktopWindow(POINT pt, out IntPtr rootHwnd)
    {
        if (IsExplorerOrDesktopPointFast(pt, out rootHwnd, out _))
        {
            return true;
        }

        // Fallback: check foreground window
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                string fgClass = GetWindowClassName(fg);
                if (fgClass is "CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW")
                {
                    rootHwnd = fg;
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    /// <summary>
    /// Resolves target file paths from Windows File Explorer or Desktop.
    /// </summary>
    /// <param name="pt">Physical screen coordinates where the gesture started or clicked.</param>
    /// <param name="requireExplorerUnderCursor">
    /// If true (mouse gestures), only resolves files when the cursor is actually over Explorer or Desktop.
    /// If false (global hotkey), falls back to foreground/open Explorer windows.
    /// </param>
    /// <param name="preferCursorItem">
    /// If true (Shift+Right-Click), checks the specific file directly under the cursor first so
    /// right-clicking an unselected file targets that file (while keeping multi-selection if cursor is on a selected item).
    /// </param>
    /// <param name="allowFocusedFallback">
    /// If true, falls back to Explorer's FocusedItem when SelectedItems is empty.
    /// </param>
    public IReadOnlyList<string> GetTargetFilePaths(
        POINT pt,
        bool requireExplorerUnderCursor = false,
        bool preferCursorItem = false,
        bool allowFocusedFallback = true)
    {
        try
        {
            bool isPointInExplorer = IsExplorerOrDesktopPointFast(pt, out IntPtr pointRootHwnd, out bool isPointDesktop);
            if (requireExplorerUnderCursor && !isPointInExplorer)
            {
                return Array.Empty<string>();
            }

            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType == null) return Array.Empty<string>();

            object? shellObj = Activator.CreateInstance(shellType);
            if (shellObj == null) return Array.Empty<string>();

            dynamic shell = shellObj;
            IntPtr fgHwnd = GetForegroundWindow();
            IntPtr preferredHwnd = isPointInExplorer && !isPointDesktop ? pointRootHwnd : fgHwnd;

            // 1. If cursor is explicitly on the Desktop, inspect Desktop first
            if (isPointDesktop)
            {
                List<string> desktopSelected = GetDesktopSelectedFilePaths(shellObj, allowFocusedFallback: allowFocusedFallback);
                if (preferCursorItem)
                {
                    string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    string publicDesktopDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                    string? uiaDesktopFile = GetPathFromUIAutomation(pt, new List<string> { desktopDir, publicDesktopDir });
                    if (!string.IsNullOrEmpty(uiaDesktopFile))
                    {
                        if (desktopSelected.Contains(uiaDesktopFile, StringComparer.OrdinalIgnoreCase))
                        {
                            App.Log($"[Explorer] Desktop Shift+Right-Click matched multi-selection ({desktopSelected.Count} item(s))");
                            return DeduplicatePaths(desktopSelected);
                        }
                        App.Log($"[Explorer] Desktop Shift+Right-Click matched cursor item: {uiaDesktopFile}");
                        return new List<string> { uiaDesktopFile };
                    }
                }

                if (desktopSelected.Count > 0)
                {
                    App.Log($"[Explorer] Matched Desktop, found {desktopSelected.Count} item(s): {string.Join(", ", desktopSelected)}");
                    return DeduplicatePaths(desktopSelected);
                }

                // Fallback to UIA at cursor on Desktop if SelectedItems was momentarily empty
                if (!preferCursorItem)
                {
                    string desktopDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                    string publicDesktopDir = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
                    string? uiaDesktopFallback = GetPathFromUIAutomation(pt, new List<string> { desktopDir, publicDesktopDir });
                    if (!string.IsNullOrEmpty(uiaDesktopFallback))
                    {
                        App.Log($"[Explorer] Desktop UIA fallback resolved item: {uiaDesktopFallback}");
                        return new List<string> { uiaDesktopFallback };
                    }
                }

                if (requireExplorerUnderCursor)
                {
                    return Array.Empty<string>();
                }
            }

            dynamic windows = shell.Windows();
            int winCount = (int)windows.Count;

            // 2. Match the exact Explorer window (and active Windows 11 tab) under the cursor or in foreground
            if (preferredHwnd != IntPtr.Zero)
            {
                IntPtr activeTabHwnd = GetActiveExplorerTabHwnd(preferredHwnd);
                List<string>? fallbackSameHwndPaths = null;
                string? activeFolderPath = null;

                for (int i = 0; i < winCount; i++)
                {
                    try
                    {
                        object? winObj = windows.Item(i);
                        if (winObj == null) continue;

                        IntPtr wHwnd = GetWindowHwnd(winObj);
                        if (wHwnd != preferredHwnd) continue;

                        bool isActiveTab = activeTabHwnd == IntPtr.Zero || GetBrowserTabHwnd(winObj) == activeTabHwnd;
                        List<string> paths = GetPathsFromWindowDocument(winObj, allowFocusedFallback: allowFocusedFallback);
                        string? folderPath = GetWindowFolderPath(winObj);

                        if (isActiveTab)
                        {
                            activeFolderPath = folderPath;

                            if (preferCursorItem && !string.IsNullOrEmpty(activeFolderPath))
                            {
                                string? uiaFile = GetPathFromUIAutomation(pt, new List<string> { activeFolderPath });
                                if (!string.IsNullOrEmpty(uiaFile))
                                {
                                    if (paths.Contains(uiaFile, StringComparer.OrdinalIgnoreCase))
                                    {
                                        App.Log($"[Explorer] Active tab HWND {wHwnd} matched cursor within {paths.Count} selected item(s)");
                                        return DeduplicatePaths(paths);
                                    }
                                    App.Log($"[Explorer] Active tab HWND {wHwnd} resolved unselected cursor item: {uiaFile}");
                                    return new List<string> { uiaFile };
                                }
                            }

                            if (paths.Count > 0)
                            {
                                App.Log($"[Explorer] Matched active Explorer window HWND {wHwnd} (tab={activeTabHwnd}), found {paths.Count} item(s): {string.Join(", ", paths)}");
                                return DeduplicatePaths(paths);
                            }

                            // Even if SelectedItems was momentarily empty during a fast drag, check UIA at point inside this active folder
                            if (!string.IsNullOrEmpty(activeFolderPath))
                            {
                                string? uiaFallback = GetPathFromUIAutomation(pt, new List<string> { activeFolderPath });
                                if (!string.IsNullOrEmpty(uiaFallback))
                                {
                                    App.Log($"[Explorer] Active tab UIA resolved item: {uiaFallback}");
                                    return new List<string> { uiaFallback };
                                }
                            }
                        }
                        else if (fallbackSameHwndPaths == null && paths.Count > 0)
                        {
                            fallbackSameHwndPaths = paths;
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Log($"[Explorer] Error inspecting Explorer window {i}: {ex.Message}");
                    }
                }

                if (fallbackSameHwndPaths != null && fallbackSameHwndPaths.Count > 0)
                {
                    App.Log($"[Explorer] Matched Explorer HWND {preferredHwnd} (tab fallback), found {fallbackSameHwndPaths.Count} item(s): {string.Join(", ", fallbackSameHwndPaths)}");
                    return DeduplicatePaths(fallbackSameHwndPaths);
                }

                // If cursor was over a real Explorer window that had NO file selected / under cursor,
                // do NOT steal files from some other background Explorer window!
                if (requireExplorerUnderCursor)
                {
                    return Array.Empty<string>();
                }
            }

            // 3. Global hotkey fallback (only when requireExplorerUnderCursor == false):
            // Check foreground Desktop first
            string fgClass = fgHwnd != IntPtr.Zero ? GetWindowClassName(fgHwnd) : string.Empty;
            if (fgClass is "Progman" or "WorkerW")
            {
                List<string> dPaths = GetDesktopSelectedFilePaths(shellObj, allowFocusedFallback: allowFocusedFallback);
                if (dPaths.Count > 0)
                {
                    App.Log($"[Explorer] Matched foreground Desktop, found {dPaths.Count} item(s): {string.Join(", ", dPaths)}");
                    return DeduplicatePaths(dPaths);
                }
            }

            // Check any open Explorer window with an active selection
            for (int i = 0; i < winCount; i++)
            {
                try
                {
                    object? winObj = windows.Item(i);
                    if (winObj == null) continue;

                    List<string> paths = GetPathsFromWindowDocument(winObj, allowFocusedFallback: allowFocusedFallback);
                    if (paths.Count > 0)
                    {
                        App.Log($"[Explorer] Fallback matched Explorer window {i}, found {paths.Count} item(s): {string.Join(", ", paths)}");
                        return DeduplicatePaths(paths);
                    }
                }
                catch (Exception ex)
                {
                    App.Log($"[Explorer] Error inspecting fallback Explorer window {i}: {ex.Message}");
                }
            }

            // Fallback Desktop
            List<string> fallbackDesk = GetDesktopSelectedFilePaths(shellObj, allowFocusedFallback: allowFocusedFallback);
            if (fallbackDesk.Count > 0)
            {
                App.Log($"[Explorer] Fallback Desktop, found {fallbackDesk.Count} item(s)");
                return DeduplicatePaths(fallbackDesk);
            }

            // Last-resort UI Automation at cursor coordinates
            var openFolderPaths = CollectCandidateFolders(windows, winCount);
            string? uiaPath = GetPathFromUIAutomation(pt, openFolderPaths);
            if (!string.IsNullOrEmpty(uiaPath) && File.Exists(uiaPath))
            {
                App.Log($"[Explorer] UIAutomation fallback found item: {uiaPath}");
                return new List<string> { uiaPath };
            }
        }
        catch (Exception ex)
        {
            App.Log($"[Explorer] GetTargetFilePaths error: {ex.Message}");
        }

        return Array.Empty<string>();
    }

    public string? GetTargetFilePath(POINT pt)
    {
        var paths = GetTargetFilePaths(pt);
        return paths.Count > 0 ? paths[0] : null;
    }

    /// <summary>
    /// Deduplicates file paths cleanly without relying on dynamic dispatch of LINQ extension methods.
    /// </summary>
    public static List<string> DeduplicatePaths(IEnumerable<string> paths)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (var path in paths)
        {
            if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
            {
                result.Add(path);
            }
        }
        return result;
    }

    private static IntPtr GetWindowHwnd(object windowObj)
    {
        try
        {
            dynamic window = windowObj;
            return new IntPtr((long)window.HWND);
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    private static string? GetWindowFolderPath(object windowObj)
    {
        try
        {
            dynamic window = windowObj;
            string? url = window.LocationURL as string;
            if (!string.IsNullOrEmpty(url) && url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
            {
                string fp = Uri.UnescapeDataString(url.Substring(8).Replace('/', '\\'));
                if (Directory.Exists(fp)) return fp;
            }
        }
        catch { }

        try
        {
            dynamic window = windowObj;
            string? folderPath = window.Document?.Folder?.Self?.Path as string;
            if (!string.IsNullOrEmpty(folderPath) && Directory.Exists(folderPath))
            {
                return folderPath;
            }
        }
        catch { }

        return null;
    }

    private static IntPtr GetActiveExplorerTabHwnd(IntPtr explorerRootHwnd)
    {
        if (explorerRootHwnd == IntPtr.Zero) return IntPtr.Zero;

        IntPtr visibleTabHwnd = IntPtr.Zero;
        try
        {
            EnumChildWindows(explorerRootHwnd, (hChild, _) =>
            {
                string cls = GetWindowClassName(hChild);
                if (cls == "ShellTabWindowClass" && IsWindowVisible(hChild))
                {
                    visibleTabHwnd = hChild;
                    return false; // Found the active visible tab
                }
                return true;
            }, IntPtr.Zero);
        }
        catch { }

        return visibleTabHwnd;
    }

    private static IntPtr GetBrowserTabHwnd(object windowObj)
    {
        try
        {
            if (windowObj is IServiceProviderCom sp)
            {
                Guid sid = SID_STopLevelBrowser;
                Guid iid = IID_IShellBrowser;
                if (sp.QueryService(ref sid, ref iid, out object? browserObj) == 0 && browserObj is IShellBrowserCom browser)
                {
                    if (browser.GetWindow(out IntPtr tabHwnd) == 0)
                    {
                        return tabHwnd;
                    }
                }
            }
        }
        catch { }

        return IntPtr.Zero;
    }

    private static List<string> CollectCandidateFolders(object windowsObj, int winCount)
    {
        var openFolderPaths = new List<string>();
        dynamic windows = windowsObj;

        for (int i = 0; i < winCount; i++)
        {
            try
            {
                object? winObj = windows.Item(i);
                if (winObj == null) continue;
                string? fp = GetWindowFolderPath(winObj);
                if (!string.IsNullOrEmpty(fp) && !openFolderPaths.Contains(fp, StringComparer.OrdinalIgnoreCase))
                {
                    openFolderPaths.Add(fp);
                }
            }
            catch { }
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] standardDirs =
        {
            Path.Combine(userProfile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)
        };
        foreach (var dir in standardDirs)
        {
            if (Directory.Exists(dir) && !openFolderPaths.Contains(dir, StringComparer.OrdinalIgnoreCase))
            {
                openFolderPaths.Add(dir);
            }
        }

        return openFolderPaths;
    }

    private List<string> GetDesktopSelectedFilePaths(object shellObj, bool allowFocusedFallback)
    {
        var list = new List<string>();
        try
        {
            dynamic shell = shellObj;
            object pvarLoc = 0;
            object pvarLocRoot = 0;
            object? desktopObj = shell.Windows().FindWindowSW(ref pvarLoc, ref pvarLocRoot, 8, out int _, 1);
            if (desktopObj != null)
            {
                return GetPathsFromWindowDocument(desktopObj, allowFocusedFallback);
            }
        }
        catch { }
        return list;
    }

    private List<string> GetPathsFromWindowDocument(object windowObj, bool allowFocusedFallback)
    {
        var list = new List<string>();
        try
        {
            dynamic window = windowObj;
            dynamic? doc = window.Document;
            if (doc == null) return list;

            dynamic? selected = doc.SelectedItems();
            int count = (int?)selected?.Count ?? 0;
            if (count > 0)
            {
                for (int i = 0; i < count; i++)
                {
                    dynamic? item = selected?.Item(i);
                    if (item != null)
                    {
                        string? path = item.Path as string;
                        if (!string.IsNullOrEmpty(path) && File.Exists(path))
                        {
                            list.Add(path);
                        }
                    }
                }
                if (list.Count > 0) return list;
            }

            if (allowFocusedFallback)
            {
                dynamic? focused = doc.FocusedItem;
                if (focused != null)
                {
                    string? path = focused.Path as string;
                    if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    {
                        list.Add(path);
                    }
                }
            }
        }
        catch { }
        return list;
    }

    private string? GetPathFromUIAutomation(POINT pt, List<string> candidateFolders)
    {
        try
        {
            var element = AutomationElement.FromPoint(new System.Windows.Point(pt.X, pt.Y));
            if (element == null) return null;

            // Check element itself and up to 6 parent levels
            var current = element;
            for (int depth = 0; depth < 6 && current != null; depth++)
            {
                string name = current.Current.Name;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    if (File.Exists(name)) return name;

                    foreach (var folder in candidateFolders)
                    {
                        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) continue;

                        string full = Path.Combine(folder, name);
                        if (File.Exists(full)) return full;

                        // Check if file extension is hidden in Explorer
                        try
                        {
                            string? match = Directory.EnumerateFiles(folder).FirstOrDefault(f =>
                                string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(Path.GetFileNameWithoutExtension(f), name, StringComparison.OrdinalIgnoreCase));
                            if (match != null) return match;
                        }
                        catch { }
                    }
                }

                current = TreeWalker.ControlViewWalker.GetParent(current);
            }
        }
        catch { }
        return null;
    }

    private static string GetWindowClassName(IntPtr hWnd)
    {
        if (hWnd == IntPtr.Zero) return string.Empty;
        var sb = new StringBuilder(256);
        GetClassName(hWnd, sb, sb.Capacity);
        return sb.ToString();
    }
}
