using System.Runtime.InteropServices;
using System.Windows.Interop;
using Serilog;

namespace CompassDesk.App.Services;

/// <summary>
/// Pure native Win32 system tray service using shell32.dll / user32.dll.
/// Zero System.Windows.Forms or System.Drawing dependencies (keeps SlimPublish pruned).
/// Raises ContextMenuRequested so a theme-aware rounded WPF popup menu can render.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 1;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private static readonly IntPtr IDI_APPLICATION = new(32512);

    private readonly ILogger _logger;
    private readonly HwndSource _messageSource;
    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreatedMsg;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private bool _isAdded;
    private string _tooltip;
    private int _disposed;

    public event Action? OpenMainWindowRequested;
    public event Action<int, int>? ContextMenuRequested;

    public bool IsVisible => _isAdded;

    public SystemTrayService(ILogger logger, string tooltip)
    {
        _logger = logger;
        _tooltip = TruncateTip(tooltip);
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        var parameters = new HwndSourceParameters("CompassDeskTraySink")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _messageSource = new HwndSource(parameters);
        _messageSource.AddHook(WndProc);
        _hwnd = _messageSource.Handle;

        LoadIcon();
    }

    private void LoadIcon()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                var smallIcons = new IntPtr[1];
                var extracted = ExtractIconExW(exePath, 0, null, smallIcons, 1);
                if (extracted > 0 && smallIcons[0] != IntPtr.Zero)
                {
                    _hIcon = smallIcons[0];
                    _ownsIcon = true;
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Debug(ex, "提取托盘图标失败，回退至默认应用图标。");
        }

        _hIcon = LoadIconW(IntPtr.Zero, IDI_APPLICATION);
        _ownsIcon = false;
    }

    public void Show()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var data = CreateNotifyData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        if (!_isAdded)
        {
            _isAdded = Shell_NotifyIconW(NIM_ADD, ref data);
            if (_isAdded)
            {
                _logger.Debug("系统托盘图标已显示。");
            }
        }
        else
        {
            Shell_NotifyIconW(NIM_MODIFY, ref data);
        }
    }

    public void Hide()
    {
        if (!_isAdded) return;
        var data = CreateNotifyData(0);
        Shell_NotifyIconW(NIM_DELETE, ref data);
        _isAdded = false;
    }

    public void UpdateTooltip(string tooltip)
    {
        _tooltip = TruncateTip(tooltip);
        if (!_isAdded || Volatile.Read(ref _disposed) != 0) return;
        var data = CreateNotifyData(NIF_TIP);
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private NOTIFYICONDATA CreateNotifyData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _hIcon,
        szTip = _tooltip
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg && _isAdded)
        {
            _isAdded = false;
            Show();
            return IntPtr.Zero;
        }

        if ((uint)msg == WM_TRAYICON)
        {
            var eventId = (uint)(lParam.ToInt64() & 0xFFFF);
            if (eventId is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                OpenMainWindowRequested?.Invoke();
                handled = true;
            }
            else if (eventId == WM_RBUTTONUP)
            {
                if (GetCursorPos(out var pt))
                {
                    ContextMenuRequested?.Invoke(pt.X, pt.Y);
                }
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private static string TruncateTip(string value)
    {
        if (string.IsNullOrEmpty(value)) return "CompassDesk";
        return value.Length <= 120 ? value : value[..120];
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Hide(); } catch { /* Ignore */ }
        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            try { DestroyIcon(_hIcon); } catch { /* Ignore */ }
            _hIcon = IntPtr.Zero;
        }
        try
        {
            _messageSource.RemoveHook(WndProc);
            _messageSource.Dispose();
        }
        catch { /* Ignore */ }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);
}
