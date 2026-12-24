using System.Runtime.InteropServices;
using System.Text;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.Services;

/// <summary>
/// Pure Win32 helper for frosted-glass desktop cards:
/// Acrylic/BlurBehind composition, rounded window corners (Win11 DWM / Win10 Region),
/// tool-window flags (hide from Alt+Tab & taskbar), and desktop-layer Z-order control.
/// </summary>
public static class DesktopGlassHelper
{
    public const int WM_SIZE = 0x0005;
    public const int SIZE_MINIMIZED = 1;
    public const int WM_SHOWWINDOW = 0x0018;
    public const int WM_WINDOWPOSCHANGING = 0x0046;
    public const int WM_SYSCOMMAND = 0x0112;
    public const int SC_MINIMIZE = 0xF020;
    public const int WM_SETTINGCHANGE = 0x001A;

    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    public const uint EVENT_SYSTEM_DESKTOPSWITCH = 0x0020;

    private const int GWL_STYLE = -16;
    private const int GWL_EXSTYLE = -20;
    private const int GWLP_HWNDPARENT = -8;
    private const long WS_MINIMIZEBOX = 0x00020000L;
    private const long WS_MAXIMIZEBOX = 0x00010000L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_APPWINDOW = 0x00040000L;
    private const long WS_EX_TOPMOST = 0x00000008L;
    private const uint GW_HWNDPREV = 3;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;
    private const uint SWP_NOOWNERZORDER = 0x0200;

    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const int SW_SHOWNOACTIVATE = 4;
    private const int SW_RESTORE = 9;
    private const int DWMWA_CLOAKED = 14;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    private static readonly IntPtr HWND_TOP = IntPtr.Zero;
    private static readonly IntPtr HWND_BOTTOM = new(1);
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    private enum AccentState
    {
        ACCENT_DISABLED = 0,
        ACCENT_ENABLE_BLURBEHIND = 3,
        ACCENT_ENABLE_ACRYLICBLURBEHIND = 4
    }

    private enum WindowCompositionAttribute
    {
        WCA_ACCENT_POLICY = 19
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public AccentState AccentState;
        public uint AccentFlags;
        public uint GradientColor; // 0xAABBGGRR
        public uint AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public WindowCompositionAttribute Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x;
        public int y;
        public int cx;
        public int cy;
        public uint flags;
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    public delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    public static bool TryGetCursorPos(out int x, out int y)
    {
        if (GetCursorPos(out var pt))
        {
            x = pt.X;
            y = pt.Y;
            return true;
        }
        x = 0;
        y = 0;
        return false;
    }

    public static bool TryGetMonitorRects(
        int screenPxX,
        int screenPxY,
        out (int Left, int Top, int Right, int Bottom) fullRect,
        out (int Left, int Top, int Right, int Bottom) workRect)
    {
        var monitor = MonitorFromPoint(new POINT { X = screenPxX, Y = screenPxY }, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(monitor, ref info))
            {
                fullRect = (info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
                workRect = (info.rcWork.Left, info.rcWork.Top, info.rcWork.Right, info.rcWork.Bottom);
                return true;
            }
        }
        fullRect = default;
        workRect = default;
        return false;
    }

    public static IntPtr InstallWinEventHook(uint eventType, WinEventDelegate callback)
        => SetWinEventHook(eventType, eventType, IntPtr.Zero, callback, 0, 0, WINEVENT_OUTOFCONTEXT);

    public static void RemoveWinEventHook(IntPtr hook)
    {
        if (hook != IntPtr.Zero)
        {
            UnhookWinEvent(hook);
        }
    }

    public static bool IsWindows11OrGreater => Environment.OSVersion.Version.Build >= 22000;

    public static bool ApplyFrostedGlass(IntPtr hwnd, AppThemeMode themeMode, double opacity, bool isDragging = false)
    {
        if (hwnd == IntPtr.Zero) return false;

        try
        {
            var clampedOpacity = double.IsFinite(opacity) ? Math.Clamp(opacity, 0.05, 1.0) : 0.55;
            uint tintBgr;
            byte alpha;
            if (themeMode == AppThemeMode.Light)
            {
                // Soft milky frosted white (R=244, G=246, B=250 -> BGR=0xFAF6F4)
                tintBgr = 0x00FAF6F4;
                alpha = (byte)Math.Clamp(Math.Round(clampedOpacity * 240), 10, 245);
            }
            else
            {
                // Smoked charcoal obsidian glass (R=14, G=16, B=22 -> BGR=0x16100E)
                tintBgr = 0x0016100E;
                alpha = (byte)Math.Clamp(Math.Round(clampedOpacity * 240), 10, 245);
            }

            var accent = new AccentPolicy
            {
                // Use lighter BlurBehind while dragging on Win10 to prevent Acrylic drag stutter.
                AccentState = !IsWindows11OrGreater && isDragging
                    ? AccentState.ACCENT_ENABLE_BLURBEHIND
                    : AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND,
                AccentFlags = 2,
                GradientColor = ((uint)alpha << 24) | tintBgr
            };

            var size = Marshal.SizeOf<AccentPolicy>();
            var ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(accent, ptr, false);
                var data = new WindowCompositionAttributeData
                {
                    Attribute = WindowCompositionAttribute.WCA_ACCENT_POLICY,
                    SizeOfData = size,
                    Data = ptr
                };
                return SetWindowCompositionAttribute(hwnd, ref data) != 0;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }
        catch
        {
            return false;
        }
    }

    public static void ApplyRoundedCorners(IntPtr hwnd, int pixelWidth, int pixelHeight, double cornerRadiusDip, double dpiScaleX, double dpiScaleY)
    {
        if (hwnd == IntPtr.Zero) return;

        try
        {
            if (IsWindows11OrGreater)
            {
                int pref = DWMWCP_ROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
                return;
            }

            if (pixelWidth <= 0 || pixelHeight <= 0) return;
            var rx = Math.Max(2, (int)Math.Round(cornerRadiusDip * dpiScaleX * 2));
            var ry = Math.Max(2, (int)Math.Round(cornerRadiusDip * dpiScaleY * 2));
            var hRgn = CreateRoundRectRgn(0, 0, pixelWidth + 1, pixelHeight + 1, rx, ry);
            if (hRgn == IntPtr.Zero) return;

            // Windows takes ownership of hRgn if SetWindowRgn succeeds; only delete on failure.
            if (SetWindowRgn(hwnd, hRgn, true) == 0)
            {
                DeleteObject(hRgn);
            }
        }
        catch
        {
            // Keep running cleanly without native rounded region if OS rejects it.
        }
    }

    public static void ConfigureDesktopToolWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            exStyle |= WS_EX_TOOLWINDOW;
            exStyle &= ~WS_EX_APPWINDOW;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));

            // Clear minimize/maximize boxes so Win+M, Win+D minimize pass, and Aero Shake skip this window.
            var style = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            style &= ~(WS_MINIMIZEBOX | WS_MAXIMIZEBOX);
            SetWindowLongPtr(hwnd, GWL_STYLE, new IntPtr(style));
        }
        catch
        {
            // Ignore style error
        }
    }

    public static IntPtr FindDesktopHostWindow()
    {
        try
        {
            var progman = FindWindowW("Progman", null);
            if (progman != IntPtr.Zero && FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                return progman;
            }

            var found = IntPtr.Zero;
            EnumWindows((hWnd, _) =>
            {
                var defView = FindWindowExW(hWnd, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (defView != IntPtr.Zero)
                {
                    var cls = new StringBuilder(64);
                    if (GetClassNameW(hWnd, cls, cls.Capacity) > 0 &&
                        string.Equals(cls.ToString(), "WorkerW", StringComparison.Ordinal))
                    {
                        found = hWnd;
                        return false;
                    }
                }
                return true;
            }, IntPtr.Zero);

            return found != IntPtr.Zero ? found : progman;
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    public static IntPtr SetDesktopOwner(IntPtr hwnd, IntPtr desktopHostHwnd)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        var host = IsWindowValid(desktopHostHwnd) ? desktopHostHwnd : FindDesktopHostWindow();
        if (host != IntPtr.Zero && GetOwnerWindow(hwnd) != host)
        {
            SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, host);
        }
        return host;
    }

    public static IntPtr AttachToDesktopOwner(IntPtr hwnd, IReadOnlyCollection<IntPtr>? excludeHwnds = null)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        var desktopHost = SetDesktopOwner(hwnd, IntPtr.Zero);
        PlaceAboveDesktopHost(hwnd, desktopHost, excludeHwnds);
        return desktopHost;
    }

    public static void DetachDesktopOwner(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetWindowLongPtr(hwnd, GWLP_HWNDPARENT, IntPtr.Zero);
    }

    public static bool IsWindowValid(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindow(hwnd);
    public static bool IsWindowVisibleNative(IntPtr hwnd) => hwnd != IntPtr.Zero && IsWindowVisible(hwnd);
    public static bool IsWindowMinimized(IntPtr hwnd) => hwnd != IntPtr.Zero && IsIconic(hwnd);
    public static IntPtr GetOwnerWindow(IntPtr hwnd) => hwnd == IntPtr.Zero ? IntPtr.Zero : GetWindowLongPtr(hwnd, GWLP_HWNDPARENT);

    public static void ShowWindowNoActivate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
        }
        ShowWindow(hwnd, SW_SHOWNOACTIVATE);
    }

    public static void SetForegroundWindowNative(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
        {
            SetForegroundWindow(hwnd);
        }
    }

    public static string GetWindowClassName(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return string.Empty;
        var sb = new StringBuilder(64);
        return GetClassNameW(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : string.Empty;
    }

    public static bool IsDesktopHostClass(IntPtr hwnd)
    {
        var cls = GetWindowClassName(hwnd);
        return string.Equals(cls, "WorkerW", StringComparison.Ordinal) ||
               string.Equals(cls, "Progman", StringComparison.Ordinal);
    }

    public static bool IsWindowCloaked(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;
    }

    public static bool HasNonEmptyRect(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        return GetWindowRect(hwnd, out var r) && r.Right > r.Left && r.Bottom > r.Top;
    }

    public static bool HasVisibleOnScreenRect(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (!GetWindowRect(hwnd, out var r)) return false;
        var w = r.Right - r.Left;
        var h = r.Bottom - r.Top;
        if (w <= 24 || h <= 24) return false;

        var vLeft = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var vTop = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var vWidth = GetSystemMetrics(SM_CXVIRTUALSCREEN);
        var vHeight = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (vWidth <= 0 || vHeight <= 0)
        {
            return r.Right > -10000 && r.Bottom > -10000;
        }

        return r.Right > vLeft && r.Left < vLeft + vWidth &&
               r.Bottom > vTop && r.Top < vTop + vHeight;
    }

    public static bool IsWindowAbove(IntPtr targetHwnd, IntPtr referenceHwnd)
    {
        if (targetHwnd == IntPtr.Zero || referenceHwnd == IntPtr.Zero) return false;
        var cur = GetWindow(referenceHwnd, GW_HWNDPREV);
        for (var i = 0; i < 2048 && cur != IntPtr.Zero; i++)
        {
            if (cur == targetHwnd) return true;
            cur = GetWindow(cur, GW_HWNDPREV);
        }
        return false;
    }

    public static IntPtr ResolveDesktopLayerAnchor(IntPtr desktopHostHwnd, IReadOnlyCollection<IntPtr>? excludeHwnds = null)
        => ResolveInsertAfterAboveDesktop(IntPtr.Zero, desktopHostHwnd, excludeHwnds);

    public static void PlaceAboveDesktopHost(IntPtr hwnd, IntPtr desktopHostHwnd, IReadOnlyCollection<IntPtr>? excludeHwnds = null)
    {
        if (hwnd == IntPtr.Zero) return;
        var insertAfter = ResolveInsertAfterAboveDesktop(hwnd, desktopHostHwnd, excludeHwnds);
        SetWindowPos(hwnd, insertAfter, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
    }

    public static void PlaceGroupAboveDesktopHost(
        IReadOnlyList<IntPtr> cardHwnds,
        IntPtr desktopHostHwnd,
        IReadOnlyCollection<IntPtr>? allCardHwnds = null)
    {
        if (cardHwnds.Count == 0) return;
        var anchor = ResolveInsertAfterAboveDesktop(IntPtr.Zero, desktopHostHwnd, allCardHwnds ?? cardHwnds);
        foreach (var hwnd in cardHwnds)
        {
            if (!IsWindowValid(hwnd)) continue;
            SetWindowPos(hwnd, anchor, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW | SWP_NOOWNERZORDER);
            anchor = hwnd;
        }
    }

    public static void SendToDesktopBottom(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static void BringToTopmost(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static void RemoveTopmost(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public static void KeepAtBottomOnWindowPosChanging(
        IntPtr lParam,
        bool blockHide,
        bool blockZOrderRaise)
    {
        if (lParam == IntPtr.Zero) return;
        var pos = Marshal.PtrToStructure<WINDOWPOS>(lParam);
        var modified = false;

        if (blockHide && (pos.flags & SWP_HIDEWINDOW) != 0)
        {
            pos.flags &= ~SWP_HIDEWINDOW;
            modified = true;
        }

        if (blockZOrderRaise && (pos.flags & SWP_NOZORDER) == 0)
        {
            // Block activation raises and explicit HWND_TOP moves without rewriting hwndInsertAfter
            // on SWP_NOACTIVATE batches so win32k can move WorkerW + all owned cards atomically during Win+D.
            if ((pos.flags & SWP_NOACTIVATE) == 0 || pos.hwndInsertAfter == HWND_TOP)
            {
                pos.flags |= SWP_NOZORDER | SWP_NOOWNERZORDER;
                modified = true;
            }
        }

        if (modified)
        {
            Marshal.StructureToPtr(pos, lParam, false);
        }
    }

    private static IntPtr ResolveInsertAfterAboveDesktop(
        IntPtr cardHwnd,
        IntPtr desktopHostHwnd,
        IReadOnlyCollection<IntPtr>? excludeHwnds)
    {
        var host = IsWindowValid(desktopHostHwnd) ? desktopHostHwnd : FindDesktopHostWindow();
        if (host == IntPtr.Zero)
        {
            return HWND_BOTTOM;
        }

        // Walk upward (towards foreground) from the desktop host so the card is placed
        // immediately below the first real visible non-topmost app window above the desktop icons layer,
        // or at HWND_TOP if none exists — keeping it strictly above WorkerW/wallpaper.
        var cur = GetWindow(host, GW_HWNDPREV);
        for (var i = 0; i < 2048 && cur != IntPtr.Zero; i++)
        {
            if (cur != cardHwnd &&
                (excludeHwnds is null || !excludeHwnds.Contains(cur)) &&
                IsWindowVisible(cur) &&
                !IsIconic(cur) &&
                !IsWindowCloaked(cur) &&
                HasVisibleOnScreenRect(cur) &&
                !IsDesktopHostClass(cur))
            {
                var exStyle = GetWindowLongPtr(cur, GWL_EXSTYLE).ToInt64();
                if ((exStyle & WS_EX_TOPMOST) == 0)
                {
                    return cur;
                }
            }
            cur = GetWindow(cur, GW_HWNDPREV);
        }

        return HWND_TOP;
    }

    private static IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(hWnd, nIndex) : new IntPtr(GetWindowLong32(hWnd, nIndex));

    private static IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(hWnd, nIndex, dwNewLong) : new IntPtr(SetWindowLong32(hWnd, nIndex, dwNewLong.ToInt32()));

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowW(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int dwAttribute, ref int pvAttribute, int cbAttribute);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", EntryPoint = "GetWindowLong")]
    private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLong")]
    private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
