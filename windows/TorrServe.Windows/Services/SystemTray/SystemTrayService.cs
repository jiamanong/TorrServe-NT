using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace TorrServe.Windows.Services.SystemTray;

/// <summary>
/// W10.28 / W10.28-rf1: minimal Windows system-tray adapter built directly on
/// <c>Shell_NotifyIconW</c> (no third-party tray package). Owns a hidden
/// top-level tool window on the UI thread that receives the tray callback,
/// <c>TaskbarCreated</c> (Explorer restart) and re-adds the icon; raises
/// <see cref="Clicked"/> on a left or right button release. The icon file is
/// loaded per status variant via <c>LoadImageW</c> and freed on swap.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 0x2A; // WM_APP + 42
    private const uint NIM_ADD = 0x0;
    private const uint NIM_MODIFY = 0x1;
    private const uint NIM_DELETE = 0x2;
    private const uint NIF_MESSAGE = 0x1;
    private const uint NIF_ICON = 0x2;
    private const uint NIF_TIP = 0x4;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x10;
    private const int SM_CXSMICON = 49;
    private const int SM_CYSMICON = 50;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const uint TrayIconId = 1;
    private const int MaxTooltipLength = 127;
    private static IntPtr _activeHwnd;

    private readonly WndProcDelegate _wndProc;
    private readonly IntPtr _hwnd;
    private readonly string _className;
    private readonly uint _taskbarCreatedMessage;
    private IntPtr _hIcon;
    private string _iconPath = string.Empty;
    private string _tooltip = string.Empty;
    private bool _added;
    private bool _disposed;

    public event EventHandler? Clicked;

    public SystemTrayService()
    {
        _wndProc = WindowProc;
        var hInstance = GetModuleHandleW(null);
        _className = "TorrServeSystemTray_" + Environment.ProcessId;
        var wc = new WNDCLASSEXW
        {
            cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = _className,
        };
        if (RegisterClassExW(ref wc) == 0)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        // Hidden top-level tool window (not HWND_MESSAGE) so the broadcast
        // TaskbarCreated reaches it after an Explorer restart.
        _hwnd = CreateWindowExW(
            (uint)WS_EX_TOOLWINDOW,
            _className,
            string.Empty,
            0,
            0,
            0,
            0,
            0,
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");
        _activeHwnd = _hwnd;
    }

    /// <summary>Adds or updates the tray icon. Safe to call on every refresh.</summary>
    public void Show(string iconPath, string tooltip)
    {
        if (_disposed) return;
        var tip = TruncateTooltip(tooltip);
        if (_added && string.Equals(_iconPath, iconPath, StringComparison.OrdinalIgnoreCase) && tip == _tooltip)
        {
            return;
        }

        if (!_added)
        {
            _iconPath = iconPath;
            _tooltip = tip;
            ReplaceIcon(iconPath);
            var data = CreateData();
            _added = Shell_NotifyIconW(NIM_ADD, ref data);
            Debug.WriteLine($"[SystemTrayService] NIM_ADD ok={_added} icon={Path.GetFileName(iconPath)} hIcon=0x{_hIcon.ToInt64():X} win32={(int)Marshal.GetLastWin32Error()}");
            return;
        }

        Update(iconPath, tooltip);
    }

    /// <summary>Updates icon and tooltip in place; re-adds if Explorer restarted.</summary>
    public void Update(string iconPath, string tooltip)
    {
        if (_disposed) return;
        if (!_added)
        {
            Show(iconPath, tooltip);
            return;
        }

        var tip = TruncateTooltip(tooltip);
        var iconChanged = !string.Equals(_iconPath, iconPath, StringComparison.OrdinalIgnoreCase);
        if (!iconChanged && tip == _tooltip)
        {
            return;
        }

        if (iconChanged)
        {
            _iconPath = iconPath;
            ReplaceIcon(iconPath);
        }
        _tooltip = tip;

        var data = CreateData();
        if (!Shell_NotifyIconW(NIM_MODIFY, ref data))
        {
            Debug.WriteLine($"[SystemTrayService] NIM_MODIFY failed win32={(int)Marshal.GetLastWin32Error()}; re-adding");
            // Taskbar restarted: the old registration is gone; add it again.
            data = CreateData();
            _added = Shell_NotifyIconW(NIM_ADD, ref data);
            Debug.WriteLine($"[SystemTrayService] NIM_ADD retry ok={_added} win32={(int)Marshal.GetLastWin32Error()}");
        }
    }

    public void Remove()
    {
        if (_disposed || !_added) return;
        var data = CreateData();
        Shell_NotifyIconW(NIM_DELETE, ref data);
        _added = false;
    }

    public static bool TryGetCursorPosition(out int x, out int y)
    {
        if (GetCursorPos(out var point))
        {
            x = point.X;
            y = point.Y;
            return true;
        }
        x = 0;
        y = 0;
        return false;
    }

    /// <summary>Screen rect of the registered tray icon (arrow anchor).</summary>
    public static bool TryGetIconRectStatic(out int left, out int top, out int right, out int bottom)
    {
        left = top = right = bottom = 0;
        var hwnd = _activeHwnd;
        if (hwnd == IntPtr.Zero) return false;
        var id = new NOTIFYICONIDENTIFIER
        {
            cbSize = Marshal.SizeOf<NOTIFYICONIDENTIFIER>(),
            hWnd = hwnd,
            uID = TrayIconId,
        };
        if (Shell_NotifyIconGetRect(ref id, out var rect) != 0) return false;
        left = rect.Left;
        top = rect.Top;
        right = rect.Right;
        bottom = rect.Bottom;
        return right > left && bottom > top;
    }

    private void ReplaceIcon(string iconPath)
    {
        var previous = _hIcon;
        _hIcon = LoadTrayIcon(iconPath);
        if (previous != IntPtr.Zero)
        {
            DestroyIcon(previous);
        }
    }

    private static IntPtr LoadTrayIcon(string iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath) || !File.Exists(iconPath))
        {
            Debug.WriteLine($"[SystemTrayService] tray icon missing: {iconPath}");
            return IntPtr.Zero;
        }
        var handle = LoadImageW(
            IntPtr.Zero,
            iconPath,
            IMAGE_ICON,
            GetSystemMetrics(SM_CXSMICON),
            GetSystemMetrics(SM_CYSMICON),
            LR_LOADFROMFILE);
        if (handle == IntPtr.Zero)
        {
            Debug.WriteLine($"[SystemTrayService] LoadImageW failed win32={(int)Marshal.GetLastWin32Error()} path={iconPath}");
        }
        return handle;
    }

    private NOTIFYICONDATAW CreateData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = TrayIconId,
        uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = CallbackMessage,
        hIcon = _hIcon,
        szTip = _tooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == CallbackMessage)
        {
            var mouseMessage = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMessage == WM_LBUTTONUP || mouseMessage == WM_RBUTTONUP)
            {
                Clicked?.Invoke(this, EventArgs.Empty);
            }
            return IntPtr.Zero;
        }
        if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
        {
            // Explorer restarted: the old registration is gone; add it again.
            _added = false;
            if (!string.IsNullOrEmpty(_iconPath)) Show(_iconPath, _tooltip);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static string TruncateTooltip(string tooltip)
    {
        tooltip ??= string.Empty;
        return tooltip.Length <= MaxTooltipLength
            ? tooltip
            : tooltip.Substring(0, MaxTooltipLength - 3) + "...";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Remove();
        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
        if (_hwnd != IntPtr.Zero)
        {
            if (_activeHwnd == _hwnd) _activeHwnd = IntPtr.Zero;
            DestroyWindow(_hwnd);
        }
        UnregisterClassW(_className, GetModuleHandleW(null));
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONIDENTIFIER
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uID;
        public Guid guidItem;
    }

    [DllImport("shell32.dll")]
    private static extern int Shell_NotifyIconGetRect(
        ref NOTIFYICONIDENTIFIER identifier,
        out RECT iconLocation);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(
        IntPtr hInst,
        string name,
        uint type,
        int cx,
        int cy,
        uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
