using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using CompassDesk.App.Localization;
using CompassDesk.App.Services;
using CompassDesk.App.Themes;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.Windows;

public sealed class TrayMenuContext
{
    public required Func<FocusSnapshot?> GetFocusSnapshot { get; init; }
    public required Func<int> GetVisibleCardCount { get; init; }
    public required Action OpenMainWindow { get; init; }
    public required Action<string> OpenModule { get; init; }
    public required Action ShowAllCards { get; init; }
    public required Action HideAllCards { get; init; }
    public required Action ToggleFocus { get; init; }
    public required Action ToggleTheme { get; init; }
    public required Func<Task<MemoryCleanupResult?>> TrimMemoryAsync { get; init; }
    public required Action ExitApplication { get; init; }
}

public partial class TrayMenuWindow : Window
{
    private const double ShadowMargin = 14.0;
    private const double ScreenEdgePadding = 6.0;

    private readonly TrayMenuContext _context;
    private readonly FadeTransition _fade;
    private readonly DispatcherTimer _statusTimer;
    private bool _readyForDeactivate;
    private bool _dismissed;
    private bool _isTrimming;
    private string? _transientStatus;
    private DateTimeOffset _transientUntil = DateTimeOffset.MinValue;

    public TrayMenuWindow(TrayMenuContext context)
    {
        InitializeComponent();
        _context = context;
        _fade = new FadeTransition(MenuCard);

        ApplySurfaceStyle(ThemeManager.CurrentMode);
        RefreshStatusAndIcons();

        ThemeManager.ThemeChanged += OnThemeChanged;
        _statusTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _statusTimer.Tick += (_, _) => RefreshStatusAndIcons();
        _statusTimer.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        DesktopGlassHelper.ConfigureDesktopToolWindow(hwnd);
    }

    protected override void OnClosed(EventArgs e)
    {
        _dismissed = true;
        _fade.Stop();
        _statusTimer.Stop();
        ThemeManager.ThemeChanged -= OnThemeChanged;
        base.OnClosed(e);
    }

    public void ShowAtCursor(int cursorPxX, int cursorPxY)
    {
        Show();
        UpdateLayout();

        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = Math.Max(0.5, dpi.DpiScaleX);
        var scaleY = Math.Max(0.5, dpi.DpiScaleY);

        var cursorDipX = cursorPxX / scaleX;
        var cursorDipY = cursorPxY / scaleY;

        double fullLeft, fullTop, fullRight, fullBottom;
        double workLeft, workTop, workRight, workBottom;
        if (DesktopGlassHelper.TryGetMonitorRects(cursorPxX, cursorPxY, out var fullRect, out var workRect))
        {
            fullLeft = fullRect.Left / scaleX;
            fullTop = fullRect.Top / scaleY;
            fullRight = fullRect.Right / scaleX;
            fullBottom = fullRect.Bottom / scaleY;
            workLeft = workRect.Left / scaleX;
            workTop = workRect.Top / scaleY;
            workRight = workRect.Right / scaleX;
            workBottom = workRect.Bottom / scaleY;
        }
        else
        {
            fullLeft = SystemParameters.VirtualScreenLeft;
            fullTop = SystemParameters.VirtualScreenTop;
            fullRight = fullLeft + SystemParameters.VirtualScreenWidth;
            fullBottom = fullTop + SystemParameters.VirtualScreenHeight;
            workLeft = SystemParameters.WorkArea.Left;
            workTop = SystemParameters.WorkArea.Top;
            workRight = SystemParameters.WorkArea.Right;
            workBottom = SystemParameters.WorkArea.Bottom;
        }

        var cardW = Math.Max(160, ActualWidth - ShadowMargin * 2);
        var cardH = Math.Max(160, ActualHeight - ShadowMargin * 2);

        // Anchor above the cursor (classic tray popup position); flip below if near top edge.
        var cardLeft = cursorDipX - cardW + 32;
        var cardTop = cursorDipY - cardH - 6;
        if (cardTop < workTop + ScreenEdgePadding)
        {
            cardTop = cursorDipY + 6;
        }

        cardLeft = Math.Clamp(cardLeft, workLeft + ScreenEdgePadding, Math.Max(workLeft + ScreenEdgePadding, workRight - cardW - ScreenEdgePadding));
        cardTop = Math.Clamp(cardTop, fullTop + ScreenEdgePadding, Math.Max(fullTop + ScreenEdgePadding, fullBottom - cardH - ScreenEdgePadding));

        Left = cardLeft - ShadowMargin;
        Top = cardTop - ShadowMargin;

        var hwnd = new WindowInteropHelper(this).Handle;
        DesktopGlassHelper.SetForegroundWindowNative(hwnd);
        Activate();
        _readyForDeactivate = true;

        PlayEntranceAnimation();
    }

    private void PlayEntranceAnimation()
    {
        _fade.Show(140);
        MenuSlideTransform.Y = 0;
        if (!SystemParameters.ClientAreaAnimation) return;
        var ease = new QuadraticEase { EasingMode = EasingMode.EaseOut };
        var slide = new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };
        MenuSlideTransform.BeginAnimation(TranslateTransform.YProperty, slide);
    }

    private void OnThemeChanged(AppThemeMode mode)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => OnThemeChanged(mode));
            return;
        }
        ApplySurfaceStyle(mode);
        RefreshStatusAndIcons();
    }

    private void ApplySurfaceStyle(AppThemeMode mode)
    {
        if (mode == AppThemeMode.Light)
        {
            MenuCard.Background = FreezeBrush(Color.FromRgb(255, 255, 255));
            MenuCard.BorderBrush = FreezeBrush(Color.FromRgb(226, 228, 234));
            MenuShadow.Opacity = 0.15;
            Resources["MenuRowHoverBrush"] = FreezeBrush(Color.FromRgb(242, 243, 246));
            Resources["MenuDividerBrush"] = FreezeBrush(Color.FromRgb(236, 238, 242));
            ThemeGlyph.Text = "\uE708"; // Moon
        }
        else
        {
            MenuCard.Background = FreezeBrush(Color.FromRgb(18, 19, 24));
            MenuCard.BorderBrush = FreezeBrush(Color.FromRgb(36, 39, 48));
            MenuShadow.Opacity = 0.56;
            Resources["MenuRowHoverBrush"] = FreezeBrush(Color.FromRgb(28, 30, 38));
            Resources["MenuDividerBrush"] = FreezeBrush(Color.FromRgb(31, 33, 42));
            ThemeGlyph.Text = "\uE706"; // Sun
        }
    }

    private void RefreshStatusAndIcons()
    {
        var snap = _context.GetFocusSnapshot();
        var isFocusing = snap is { Phase: FocusPhase.Focusing or FocusPhase.ShortBreak or FocusPhase.LongBreak };
        var isPaused = snap is { Phase: FocusPhase.Paused };

        if (isFocusing)
        {
            FocusGlyph.Text = "\uE769"; // Pause
            FocusQuickBtn.ToolTip = Loc.T("tray.quick.focusPause");
            FocusQuickBtn.SetResourceReference(ForegroundProperty, "AccentBrush");
        }
        else
        {
            FocusGlyph.Text = "\uE768"; // Play
            FocusQuickBtn.ToolTip = Loc.T(isPaused ? "tray.quick.focusResume" : "tray.quick.focusStart");
            FocusQuickBtn.SetResourceReference(ForegroundProperty, "TextSecondaryBrush");
        }

        if (_transientStatus is not null && DateTimeOffset.UtcNow < _transientUntil)
        {
            StatusText.Text = _transientStatus;
            StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "AccentBrush");
            return;
        }
        _transientStatus = null;

        if (isFocusing && snap is not null)
        {
            StatusText.Text = Loc.F("tray.status.focusing", FormatMmSs(snap.Remaining));
            StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "AccentBrush");
        }
        else if (isPaused && snap is not null)
        {
            StatusText.Text = Loc.F("tray.status.paused", FormatMmSs(snap.Remaining));
            StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        }
        else
        {
            var count = _context.GetVisibleCardCount();
            StatusText.Text = count > 0
                ? Loc.F("tray.status.cardsVisible", count)
                : Loc.T("tray.status.idle");
            StatusText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextSecondaryBrush");
        }
    }

    private static string FormatMmSs(TimeSpan remaining)
    {
        var secs = Math.Max(0, (int)Math.Ceiling(remaining.TotalSeconds));
        return $"{secs / 60:00}:{secs % 60:00}";
    }

    private void DismissAndRun(Action action)
    {
        if (_dismissed) return;
        Dismiss();
        action();
    }

    private async void Dismiss()
    {
        if (_dismissed) return;
        _dismissed = true;
        IsHitTestVisible = false;
        _statusTimer.Stop();
        try
        {
            if (await _fade.HideAsync(95) && IsVisible) Close();
        }
        catch (InvalidOperationException)
        {
            // 与退出流程竞争时窗口可能已关闭。
        }
    }

    private void Window_OnDeactivated(object? sender, EventArgs e)
    {
        if (_readyForDeactivate)
        {
            Dismiss();
        }
    }

    private void Window_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Dismiss();
            e.Handled = true;
        }
    }

    private void OpenMain_OnClick(object sender, RoutedEventArgs e) => DismissAndRun(_context.OpenMainWindow);
    private void OpenDesktopCards_OnClick(object sender, RoutedEventArgs e) => DismissAndRun(() => _context.OpenModule("module.desktopcards"));
    private void ShowAllCards_OnClick(object sender, RoutedEventArgs e) => DismissAndRun(_context.ShowAllCards);
    private void HideAllCards_OnClick(object sender, RoutedEventArgs e) => DismissAndRun(_context.HideAllCards);
    private void OpenSettings_OnClick(object sender, RoutedEventArgs e) => DismissAndRun(() => _context.OpenModule("module.settings"));
    private void Exit_OnClick(object sender, RoutedEventArgs e) => DismissAndRun(_context.ExitApplication);

    private void ToggleFocus_OnClick(object sender, RoutedEventArgs e)
    {
        _context.ToggleFocus();
        RefreshStatusAndIcons();
    }

    private void ToggleTheme_OnClick(object sender, RoutedEventArgs e)
    {
        _context.ToggleTheme();
        ApplySurfaceStyle(ThemeManager.CurrentMode);
        RefreshStatusAndIcons();
    }

    private async void TrimMemory_OnClick(object sender, RoutedEventArgs e)
    {
        if (_isTrimming) return;
        _isTrimming = true;
        MemQuickBtn.IsEnabled = false;
        _transientStatus = Loc.T("sysmon.memCleaning");
        _transientUntil = DateTimeOffset.UtcNow.AddSeconds(10);
        RefreshStatusAndIcons();

        try
        {
            var result = await _context.TrimMemoryAsync();
            if (!_dismissed)
            {
                _transientStatus = result is { FreedMb: >= 1.0 }
                    ? Loc.F("tray.status.memFreed", (int)Math.Round(result.FreedMb))
                    : Loc.T("tray.status.memTrimmed");
                _transientUntil = DateTimeOffset.UtcNow.AddSeconds(3);
                RefreshStatusAndIcons();
            }
        }
        finally
        {
            _isTrimming = false;
            MemQuickBtn.IsEnabled = true;
        }
    }

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }
}
