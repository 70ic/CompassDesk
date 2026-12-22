using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using CompassDesk.App.ViewModels;

namespace CompassDesk.App;

public partial class MainWindow : Window
{
    private const double ShadowMargin = 14;
    private const double OuterCornerRadius = 12;
    private const double InnerCornerRadius = 11;
    private const double ResizeOverlap = 6;

    private const int WM_GETMINMAXINFO = 0x0024;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    private readonly RectangleGeometry _contentClip = new();
    private HwndSource? _hwndSource;

    public MainWindow()
    {
        InitializeComponent();
        UpdateWindowFrame();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwndSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        _hwndSource?.AddHook(WndProc);
        UpdateWindowFrame();
    }

    protected override void OnClosed(EventArgs e)
    {
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        base.OnClosed(e);
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleMaximize(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateWindowFrame();
        if (DataContext is MainViewModel vm)
            vm.SetWindowMinimized(WindowState == WindowState.Minimized);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateWindowFrame();
    }

    private void WindowContent_OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateWindowContentClip();

    private void UpdateWindowFrame()
    {
        var maximized = WindowState == WindowState.Maximized;
        var chrome = WindowChrome.GetWindowChrome(this);

        if (maximized)
        {
            OuterRoot.Margin = new Thickness(0);
            ShadowLayer.Visibility = Visibility.Collapsed;
            WindowFrame.CornerRadius = new CornerRadius(0);
            WindowFrame.BorderThickness = new Thickness(0);
            if (chrome is not null)
            {
                chrome.ResizeBorderThickness = new Thickness(0);
                chrome.CaptionHeight = TitleBar.Height;
            }
        }
        else
        {
            OuterRoot.Margin = new Thickness(ShadowMargin);
            ShadowLayer.Visibility = Visibility.Visible;
            WindowFrame.CornerRadius = new CornerRadius(OuterCornerRadius);
            WindowFrame.BorderThickness = new Thickness(1);
            if (chrome is not null)
            {
                var resizeThickness = ShadowMargin + ResizeOverlap;
                chrome.ResizeBorderThickness = new Thickness(resizeThickness);
                chrome.CaptionHeight = Math.Max(0, ShadowMargin + 1 + TitleBar.Height - resizeThickness);
            }
        }

        UpdateWindowContentClip();
    }

    private void UpdateWindowContentClip()
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowContent.Clip = null;
            return;
        }

        if (WindowContent.ActualWidth <= 0 || WindowContent.ActualHeight <= 0)
            return;

        _contentClip.Rect = new Rect(0, 0, WindowContent.ActualWidth, WindowContent.ActualHeight);
        _contentClip.RadiusX = InnerCornerRadius;
        _contentClip.RadiusY = InnerCornerRadius;
        WindowContent.Clip = _contentClip;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_GETMINMAXINFO)
        {
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor != IntPtr.Zero)
            {
                var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfoW(monitor, ref monitorInfo))
                {
                    var work = monitorInfo.rcWork;
                    var full = monitorInfo.rcMonitor;
                    mmi.ptMaxPosition.X = work.Left - full.Left;
                    mmi.ptMaxPosition.Y = work.Top - full.Top;
                    mmi.ptMaxSize.X = work.Right - work.Left;
                    mmi.ptMaxSize.Y = work.Bottom - work.Top;
                }
            }

            var dpi = VisualTreeHelper.GetDpi(this);
            mmi.ptMinTrackSize.X = (int)Math.Ceiling(MinWidth * dpi.DpiScaleX);
            mmi.ptMinTrackSize.Y = (int)Math.Ceiling(MinHeight * dpi.DpiScaleY);
            Marshal.StructureToPtr(mmi, lParam, true);
            handled = true;
        }

        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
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

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO lpmi);

    private void MainWindow_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            QuickSearchBox.Focus();
            QuickSearchBox.SelectAll();
            e.Handled = true;
        }
    }

    private void QuickSearchBox_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel vm)
        {
            vm.QuickSearchSubmitCommand.Execute(null);
            e.Handled = true;
        }
    }
}
