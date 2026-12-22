using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using CompassDesk.App.ViewModels;

namespace CompassDesk.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        UpdateWindowFrame(VisualTreeHelper.GetDpi(this));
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

    private void UpdateWindowFrame(DpiScale dpi)
    {
        // 最大化后系统会把可缩放边框放在工作区外，标题栏与内容需要一同内缩。
        var maximized = WindowState == WindowState.Maximized;
        var inset = maximized ? GetFrameInset(dpi) : 0;
        WindowContent.Margin = new Thickness(inset);
        CaptionResizeEdges.Visibility = maximized ? Visibility.Collapsed : Visibility.Visible;
        var chrome = WindowChrome.GetWindowChrome(this);
        chrome.CaptionHeight = TitleBar.Height + inset - chrome.ResizeBorderThickness.Top;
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
