using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using RadialConvert.Core.Models;
using RadialConvert.UI;

namespace RadialConvert.Core.Services;

public class GlobalInputHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;

    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;

    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;

    private const int VK_ESCAPE = 0x1B;
    private const int VK_SHIFT = 0x10;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;

    private delegate IntPtr LowLevelHookProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelHookProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    private const uint EXTRA_INFO_SYNTHETIC = 0x54414E47; // "TANG"
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);

    private readonly LowLevelHookProc _mouseProc;
    private readonly LowLevelHookProc _keyboardProc;
    private IntPtr _mouseHookId = IntPtr.Zero;
    private IntPtr _keyboardHookId = IntPtr.Zero;

    private readonly ExplorerService _explorerService;
    private readonly ImageConverter _imageConverter;
    private readonly Action<IReadOnlyList<string>> _onConversionSuccess;

    private volatile bool _isRadialMenuOpen = false;
    private volatile bool _openedByDrag = false;
    private volatile bool _isShiftRightPending = false;
    private volatile bool _isLeftDown = false;
    private volatile bool _leftDownStartedInExplorer = false;
    private volatile bool _dragTriggered = false;
    private POINT _leftDownPt;
    private POINT _lastMousePt;

    private RadialMenuWindow? _currentRadialWindow = null;
    private IReadOnlyList<string>? _currentFilePaths = null;
    private int _conversionGuard = 0;

    public GlobalInputHook(
        ExplorerService explorerService,
        ImageConverter imageConverter,
        Action<IReadOnlyList<string>> onConversionSuccess)
    {
        _explorerService = explorerService;
        _imageConverter = imageConverter;
        _onConversionSuccess = onConversionSuccess;
        _mouseProc = MouseHookCallback;
        _keyboardProc = KeyboardHookCallback;
    }

    public bool IsRunning => _mouseHookId != IntPtr.Zero;

    public void Start()
    {
        if (_mouseHookId != IntPtr.Zero) return;

        IntPtr hMod = IntPtr.Zero;
        try
        {
            using var curProcess = Process.GetCurrentProcess();
            using var curModule = curProcess.MainModule;
            string? modName = curModule?.ModuleName;
            if (!string.IsNullOrEmpty(modName))
            {
                hMod = GetModuleHandle(modName);
            }
        }
        catch { }

        if (hMod == IntPtr.Zero)
        {
            hMod = GetModuleHandle(null);
        }

        _mouseHookId = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hMod, 0);
        if (_mouseHookId == IntPtr.Zero)
        {
            _mouseHookId = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, IntPtr.Zero, 0);
        }

        _keyboardHookId = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, hMod, 0);
        if (_keyboardHookId == IntPtr.Zero)
        {
            _keyboardHookId = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardProc, IntPtr.Zero, 0);
        }

        App.Log($"[InputHook] Hooks installed: Mouse={_mouseHookId != IntPtr.Zero}, Keyboard={_keyboardHookId != IntPtr.Zero}");
    }

    public void Stop()
    {
        if (_mouseHookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_mouseHookId);
            _mouseHookId = IntPtr.Zero;
        }

        if (_keyboardHookId != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHookId);
            _keyboardHookId = IntPtr.Zero;
        }

        CloseRadialMenu();
    }

    /// <summary>
    /// Opens the radial menu for the current Explorer selection at the cursor position.
    /// Used by the Ctrl+Shift+X global hotkey so all triggers share one consistent lifecycle.
    /// Returns true if the wheel was opened, or false if no convertible selection was found.
    /// </summary>
    public bool TriggerAtCursorForHotkey()
    {
        GetCursorPos(out var cPt);
        var expPt = new ExplorerService.POINT { X = cPt.x, Y = cPt.y };
        var files = _explorerService.GetTargetFilePaths(
            expPt,
            requireExplorerUnderCursor: false,
            preferCursorItem: false,
            allowFocusedFallback: true);

        if (files == null || files.Count == 0 || !_imageConverter.CanHandleAll(files))
        {
            App.Log($"[InputHook] Hotkey found no convertible selection (count={files?.Count ?? 0})");
            return false;
        }

        var options = _imageConverter.GetOptions(files);
        if (options == null || options.Count == 0)
        {
            return false;
        }

        App.Log($"[InputHook] Opening Hotkey radial wheel for {files.Count} file(s) with {options.Count} options at ({cPt.x}, {cPt.y})");
        OpenRadialMenuOnUiThread(files, options, cPt.x, cPt.y, dragMode: false);
        return true;
    }

    private static bool IsShiftPressed()
    {
        return (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0 ||
               (GetAsyncKeyState(VK_LSHIFT) & 0x8000) != 0 ||
               (GetAsyncKeyState(VK_RSHIFT) & 0x8000) != 0;
    }

    private IntPtr KeyboardHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            int msg = wParam.ToInt32();
            if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
            {
                var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

                // Escape closes the radial wheel even when the wheel isn't focused
                if (kb.vkCode == VK_ESCAPE && _isRadialMenuOpen)
                {
                    Application.Current?.Dispatcher.BeginInvoke(CloseRadialMenu);
                }
                // User started dragging a file first, THEN pressed Shift -> summon wheel immediately!
                else if ((kb.vkCode == VK_SHIFT || kb.vkCode == VK_LSHIFT || kb.vkCode == VK_RSHIFT)
                         && _isLeftDown
                         && _leftDownStartedInExplorer
                         && !_dragTriggered
                         && !_isRadialMenuOpen)
                {
                    int dx = _lastMousePt.x - _leftDownPt.x;
                    int dy = _lastMousePt.y - _leftDownPt.y;
                    int distSq = dx * dx + dy * dy;

                    if (distSq >= 16)
                    {
                        var startPt = _leftDownPt;
                        var curPt = _lastMousePt;
                        _dragTriggered = true;
                        App.Log($"[InputHook] Drag + Shift (via Shift keydown) at ({curPt.x}, {curPt.y}), start=({startPt.x}, {startPt.y}), distSq={distSq}");
                        RunOnStaWorker(() => ProcessDragStart(startPt, curPt));
                    }
                }
            }
        }

        return CallNextHookEx(_keyboardHookId, nCode, wParam, lParam);
    }

    private IntPtr MouseHookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            if (hookStruct.dwExtraInfo == (IntPtr)EXTRA_INFO_SYNTHETIC)
            {
                return CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
            }

            int msg = wParam.ToInt32();
            var pt = hookStruct.pt;
            _lastMousePt = pt;

            if (msg == WM_LBUTTONDOWN)
            {
                if (_isRadialMenuOpen && !_openedByDrag)
                {
                    // Click outside an open click-mode wheel dismisses it cleanly
                    var clickPt = pt;
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (_isRadialMenuOpen && !_openedByDrag && _currentRadialWindow != null)
                        {
                            if (!_currentRadialWindow.IsPointInsideWheel(clickPt.x, clickPt.y))
                            {
                                CloseRadialMenu();
                            }
                        }
                    });
                }
                else if (!_isRadialMenuOpen)
                {
                    _isLeftDown = true;
                    _leftDownPt = pt;
                    _dragTriggered = false;
                    var expPt = new ExplorerService.POINT { X = pt.x, Y = pt.y };
                    _leftDownStartedInExplorer = _explorerService.IsExplorerOrDesktopPointFast(expPt, out _, out _);
                }
            }
            else if (msg == WM_LBUTTONUP)
            {
                bool wasDragMenuOpen = _isRadialMenuOpen && _openedByDrag;
                _isLeftDown = false;
                _leftDownStartedInExplorer = false;
                _dragTriggered = false;

                // On Drag Release (Drop on slice, release in center hub to click, or outside to cancel)
                if (wasDragMenuOpen)
                {
                    var releasePt = pt;
                    // Run asynchronously after a brief yield so WPF's OLE Drop handler gets first chance
                    // to absorb Explorer's drag cleanly without moving the original file on disk.
                    Task.Delay(30).ContinueWith(_ =>
                    {
                        Application.Current?.Dispatcher.BeginInvoke(() =>
                        {
                            if (!_isRadialMenuOpen || !_openedByDrag || _currentRadialWindow == null)
                            {
                                return; // Already handled by OLE Drop
                            }

                            _currentRadialWindow.UpdateCursor(releasePt.x, releasePt.y);
                            var selectedOption = _currentRadialWindow.GetSelectedOption();
                            if (selectedOption != null && _currentFilePaths != null && _currentFilePaths.Count > 0)
                            {
                                ExecuteConversion(_currentFilePaths, selectedOption);
                            }
                            else if (_currentRadialWindow.IsPointInCenterHub(releasePt.x, releasePt.y))
                            {
                                // Released inside the center hub -> switch to click mode so user can click a slice!
                                _openedByDrag = false;
                                _currentRadialWindow.SwitchToClickMode();
                            }
                            else
                            {
                                CloseRadialMenu();
                            }
                        });
                    });
                }
            }
            else if (msg == WM_RBUTTONDOWN)
            {
                if (_isRadialMenuOpen)
                {
                    var clickPt = pt;
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (_isRadialMenuOpen && _currentRadialWindow != null && !_currentRadialWindow.IsPointInsideWheel(clickPt.x, clickPt.y))
                        {
                            CloseRadialMenu();
                        }
                    });
                }
                else if (IsShiftPressed())
                {
                    // Fast check (<0.05ms): only intercept Shift+Right-Click inside File Explorer or Desktop!
                    var expPt = new ExplorerService.POINT { X = pt.x, Y = pt.y };
                    if (_explorerService.IsExplorerOrDesktopPointFast(expPt, out _, out _))
                    {
                        App.Log($"[InputHook] Shift+Right-Click detected in Explorer/Desktop at ({pt.x}, {pt.y})");
                        _isShiftRightPending = true;

                        var capturedPt = pt;
                        RunOnStaWorker(() => ProcessShiftRightClick(capturedPt));

                        return (IntPtr)1; // Swallow WM_RBUTTONDOWN while checking file type
                    }
                }
            }
            else if (msg == WM_MOUSEMOVE)
            {
                // Drag + Shift detection (works whether Shift was held before dragging OR pressed while moving)
                if (_isLeftDown && _leftDownStartedInExplorer && !_dragTriggered && !_isRadialMenuOpen)
                {
                    int dx = pt.x - _leftDownPt.x;
                    int dy = pt.y - _leftDownPt.y;
                    int distSq = dx * dx + dy * dy;

                    if (distSq >= 36 && IsShiftPressed())
                    {
                        var startPt = _leftDownPt;
                        var curPt = pt;
                        _dragTriggered = true;
                        App.Log($"[InputHook] Drag + Shift detected at ({curPt.x}, {curPt.y}), start=({startPt.x}, {startPt.y}), distSq={distSq}");
                        RunOnStaWorker(() => ProcessDragStart(startPt, curPt));
                    }
                }

                if (_isRadialMenuOpen && _currentRadialWindow != null)
                {
                    var movePt = pt;
                    var win = _currentRadialWindow;
                    win.Dispatcher.BeginInvoke(() =>
                    {
                        if (_isRadialMenuOpen && _currentRadialWindow == win)
                        {
                            win.UpdateCursor(movePt.x, movePt.y);
                        }
                    });
                }
            }
            else if (msg == WM_RBUTTONUP)
            {
                if (_isRadialMenuOpen)
                {
                    var releasePt = pt;
                    Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        if (_currentRadialWindow != null && _currentFilePaths != null && _currentFilePaths.Count > 0)
                        {
                            _currentRadialWindow.UpdateCursor(releasePt.x, releasePt.y);
                            var selectedOption = _currentRadialWindow.GetSelectedOption();
                            if (selectedOption != null)
                            {
                                ExecuteConversion(_currentFilePaths, selectedOption);
                            }
                            // If released in center hub (quick Shift+Right-Click tap), keep menu open for clicking!
                        }
                    });

                    return (IntPtr)1; // Swallow
                }

                if (_isShiftRightPending)
                {
                    return (IntPtr)1; // Swallow while pending
                }
            }
        }

        return CallNextHookEx(_mouseHookId, nCode, wParam, lParam);
    }

    private static void RunOnStaWorker(Action action)
    {
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                App.Log($"[InputHook] STA worker exception: {ex}");
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private void ProcessDragStart(POINT dragStartPt, POINT currentPt)
    {
        try
        {
            App.Log($"[InputHook] ProcessDragStart start=({dragStartPt.x}, {dragStartPt.y}) cur=({currentPt.x}, {currentPt.y})");
            var expStartPt = new ExplorerService.POINT { X = dragStartPt.x, Y = dragStartPt.y };

            // Use dragStartPt (where user clicked the file) and require Explorer/Desktop;
            // disable FocusedItem fallback so box-selecting empty space doesn't open the wheel.
            var filePaths = _explorerService.GetTargetFilePaths(
                expStartPt,
                requireExplorerUnderCursor: true,
                preferCursorItem: false,
                allowFocusedFallback: false);

            if (filePaths == null || filePaths.Count == 0 || !_imageConverter.CanHandleAll(filePaths))
            {
                App.Log($"[InputHook] Drag rejected: count={filePaths?.Count ?? 0}, canHandle={_imageConverter.CanHandleAll(filePaths ?? Array.Empty<string>())}");
                // Keep _dragTriggered = true until WM_LBUTTONUP so we never spam COM on every mousemove!
                return;
            }

            var options = _imageConverter.GetOptions(filePaths);
            if (options == null || options.Count == 0)
            {
                App.Log("[InputHook] Drag rejected: no options available");
                return;
            }

            // Use live cursor coordinates at the moment the wheel opens so it centers directly under the pointer
            GetCursorPos(out var livePt);
            App.Log($"[InputHook] Opening drag radial wheel for {filePaths.Count} file(s) with {options.Count} options at ({livePt.x}, {livePt.y})");
            OpenRadialMenuOnUiThread(filePaths, options, livePt.x, livePt.y, dragMode: true);
        }
        catch (Exception ex)
        {
            App.Log($"[InputHook] Error starting drag radial menu: {ex}");
        }
    }

    private void ProcessShiftRightClick(POINT pt)
    {
        try
        {
            App.Log($"[InputHook] ProcessShiftRightClick at ({pt.x}, {pt.y})");
            var expPt = new ExplorerService.POINT { X = pt.x, Y = pt.y };

            var filePaths = _explorerService.GetTargetFilePaths(
                expPt,
                requireExplorerUnderCursor: true,
                preferCursorItem: true,
                allowFocusedFallback: false);

            if (filePaths != null && filePaths.Count > 0 && _imageConverter.CanHandleAll(filePaths))
            {
                var options = _imageConverter.GetOptions(filePaths);
                if (options != null && options.Count > 0)
                {
                    App.Log($"[InputHook] Opening Shift+Right-Click radial wheel for {filePaths.Count} file(s) with {options.Count} options at ({pt.x}, {pt.y})");
                    _isShiftRightPending = false;
                    OpenRadialMenuOnUiThread(filePaths, options, pt.x, pt.y, dragMode: false);
                    return;
                }
            }

            App.Log($"[InputHook] Shift+Right-Click pass through (unhandled): count={filePaths?.Count ?? 0}");
            _isShiftRightPending = false;
            PassThroughRightClick();
        }
        catch (Exception ex)
        {
            App.Log($"[InputHook] Error processing shift right click: {ex}");
            _isShiftRightPending = false;
            PassThroughRightClick();
        }
    }

    private void OpenRadialMenuOnUiThread(
        IReadOnlyList<string> filePaths,
        IReadOnlyList<ConversionOption> options,
        int screenX,
        int screenY,
        bool dragMode)
    {
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            CloseRadialMenu();

            bool effectiveDragMode = dragMode && _isLeftDown;
            Interlocked.Exchange(ref _conversionGuard, 0);
            _currentFilePaths = filePaths;
            _openedByDrag = effectiveDragMode;
            _isRadialMenuOpen = true;

            var window = new RadialMenuWindow(filePaths, options, screenX, screenY, dragMode: effectiveDragMode);
            _currentRadialWindow = window;

            window.OnOptionSelected += (selectedOption) =>
            {
                if (_currentFilePaths != null && _currentFilePaths.Count > 0)
                {
                    ExecuteConversion(_currentFilePaths, selectedOption);
                }
            };

            window.OnFilesDropped += (droppedFiles, selectedOption) =>
            {
                ExecuteConversion(droppedFiles, selectedOption);
            };

            window.OnDroppedInCenterHub += () =>
            {
                _openedByDrag = false;
                window.SwitchToClickMode();
            };

            window.Closed += (s, e) =>
            {
                if (_currentRadialWindow == window)
                {
                    _isRadialMenuOpen = false;
                    _openedByDrag = false;
                    _currentRadialWindow = null;
                    _currentFilePaths = null;
                }
            };

            window.Show();
            if (!effectiveDragMode)
            {
                window.Activate();
            }
        });
    }

    private static void PassThroughRightClick()
    {
        mouse_event(MOUSEEVENTF_RIGHTDOWN, 0, 0, 0, (UIntPtr)EXTRA_INFO_SYNTHETIC);
        mouse_event(MOUSEEVENTF_RIGHTUP, 0, 0, 0, (UIntPtr)EXTRA_INFO_SYNTHETIC);
    }

    private void ExecuteConversion(IReadOnlyList<string> sourceFiles, ConversionOption selectedOption)
    {
        // Atomic guard prevents double-conversion if both OLE Drop and WM_LBUTTONUP fire
        if (Interlocked.CompareExchange(ref _conversionGuard, 1, 0) != 0)
        {
            return;
        }

        App.Log($"[InputHook] ExecuteConversion called for {sourceFiles.Count} file(s) -> {selectedOption.Id} ({selectedOption.TargetExtension})");
        if (_currentRadialWindow == null) return;

        var windowToClose = _currentRadialWindow;
        _currentRadialWindow = null;
        _currentFilePaths = null;
        _isRadialMenuOpen = false;
        _openedByDrag = false;

        windowToClose.ShowConvertingFeedback(selectedOption.TargetExtension);

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150);
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    try { windowToClose.Close(); } catch { }
                });

                var createdPaths = await _imageConverter.ConvertBatchAsync(sourceFiles, selectedOption.Id);
                App.Log($"[InputHook] Successfully converted {createdPaths.Count} file(s): {string.Join(", ", createdPaths)}");
                _onConversionSuccess?.Invoke(createdPaths);
            }
            catch (Exception ex)
            {
                App.Log($"[InputHook] Conversion failed: {ex}");
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    MessageBox.Show(
                        $"Failed to convert file(s):\n{ex.Message}",
                        "O-Tangerine Error",
                        MessageBoxButton.OK,
                        MessageBoxImage.Error);
                });
            }
        });
    }

    private void CloseRadialMenu()
    {
        if (_currentRadialWindow != null)
        {
            var win = _currentRadialWindow;
            _currentRadialWindow = null;
            try
            {
                win.Close();
            }
            catch { }
        }
        _isRadialMenuOpen = false;
        _openedByDrag = false;
        _currentFilePaths = null;
    }

    public void Dispose()
    {
        Stop();
    }
}
