using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using CompassDesk.App.Themes;
using CompassDesk.App.ViewModels;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App;

public partial class MainWindow : Window
{
    private const double OuterCornerRadius = 12;
    private const double InnerCornerRadius = 11;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;

    private static readonly bool IsWindows11OrGreater = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    private readonly RectangleGeometry _contentClip = new();

    public MainWindow()
    {
        InitializeComponent();
        UpdateWindowFrame(VisualTreeHelper.GetDpi(this));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        if (IsWindows11OrGreater)
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            var preference = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
        }

        ApplyImmersiveDarkMode(ThemeManager.CurrentMode == AppThemeMode.Dark);
        UpdateWindowFrame(VisualTreeHelper.GetDpi(this));
    }

    public void ApplyImmersiveDarkMode(bool isDark)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        var dark = isDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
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
        UpdateWindowFrame(VisualTreeHelper.GetDpi(this));
        if (DataContext is MainViewModel vm)
            vm.SetWindowMinimized(WindowState == WindowState.Minimized);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateWindowFrame(newDpi);
    }

    private void WindowContent_OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateWindowContentClip();

    private void UpdateWindowFrame(DpiScale dpi)
    {
        // 保持原生非分层窗口风格以保留 Windows DWM 最大化 / 还原 / 最小化动画。
        var maximized = WindowState == WindowState.Maximized;
        var inset = maximized ? GetFrameInset(dpi) : 0;
        WindowFrame.Margin = new Thickness(inset);
        WindowFrame.CornerRadius = maximized || IsWindows11OrGreater ? new CornerRadius(0) : new CornerRadius(OuterCornerRadius);
        WindowFrame.BorderThickness = maximized || IsWindows11OrGreater ? new Thickness(0) : new Thickness(1);
        CaptionResizeEdges.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;

        var chrome = WindowChrome.GetWindowChrome(this);
        if (chrome is not null)
            chrome.CaptionHeight = TitleBar.Height + inset - chrome.ResizeBorderThickness.Top;

        UpdateWindowContentClip();
    }

    private void UpdateWindowContentClip()
    {
        if (WindowState == WindowState.Maximized || IsWindows11OrGreater)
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

    private static double GetFrameInset(DpiScale dpi)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
            return Math.Max(0, (SystemParameters.MaximizedPrimaryScreenWidth - SystemParameters.WorkArea.Width) / 2);

        const int SM_CXSIZEFRAME = 32, SM_CXPADDEDBORDER = 92;
        var pixelsPerInch = (uint)Math.Round(dpi.PixelsPerInchX);
        return (GetSystemMetricsForDpi(SM_CXSIZEFRAME, pixelsPerInch)
                + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, pixelsPerInch)) / dpi.DpiScaleX;
    }

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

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
