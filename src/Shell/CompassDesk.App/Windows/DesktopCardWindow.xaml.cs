using System.ComponentModel;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CompassDesk.App.Services;
using CompassDesk.App.Themes;
using CompassDesk.App.ViewModels;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.Windows;

public partial class DesktopCardWindow : Window
{
    private const double InnerCornerRadiusDip = 13.5;

    private readonly RectangleGeometry _contentClip = new();
    private readonly FadeTransition _fade;
    private readonly DesktopWallpaperBackdropService? _backdropService;
    private readonly Func<IReadOnlyCollection<IntPtr>>? _getSiblingCardHwnds;
    private readonly Action? _requestLayerReassert;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private IntPtr _desktopOwnerHwnd;
    private DesktopCardWindowViewModel? _vm;
    private AppThemeMode _themeMode = AppThemeMode.Dark;
    private double? _liveOpacityOverride;
    private bool _nativeBlurActive;
    private bool _isDragging;
    private bool _isResizing;
    private bool _isEnforcingZOrder;
    private bool _isClosingOrHidden;
    private double _resizeStartWidth;
    private double _resizeStartHeight;
    private bool _hasResizeStartCursor;
    private int _resizeStartCursorX;
    private int _resizeStartCursorY;

    public bool AllowProgrammaticClose { get; set; }
    internal bool IsHiding => _isClosingOrHidden;
    public bool IsResizingOrDragging => _isDragging || _isResizing;
    public IntPtr WindowHandle => _hwnd;
    public bool IsCardTopmost => _vm?.IsTopmost ?? Topmost;
    internal IntPtr DesktopOwnerHandle { get => _desktopOwnerHwnd; set => _desktopOwnerHwnd = value; }
    internal void SetEnforcingZOrder(bool enforcing) => _isEnforcingZOrder = enforcing;

    public DesktopCardWindow(
        DesktopCardWindowViewModel viewModel,
        DesktopWallpaperBackdropService? backdropService = null,
        Func<IReadOnlyCollection<IntPtr>>? getSiblingCardHwnds = null,
        Action? requestLayerReassert = null)
    {
        InitializeComponent();
        _fade = new FadeTransition(this);
        _vm = viewModel;
        _backdropService = backdropService;
        _getSiblingCardHwnds = getSiblingCardHwnds;
        _requestLayerReassert = requestLayerReassert;
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _themeMode = ThemeManager.CurrentMode;
        Loaded += (_, _) =>
        {
            UpdateContentClip();
            UpdateBackdropViewbox();
            ApplyGlassAppearance(_themeMode, _liveOpacityOverride);
        };
    }

    internal void ShowCard()
    {
        if (IsVisible && !_isClosingOrHidden) return;
        _isClosingOrHidden = false;
        IsHitTestVisible = true;
        if (!IsVisible)
        {
            Opacity = 0;
            Show();
        }
        _fade.Show();
    }

    internal Task<bool> FadeOutAsync()
    {
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox tb && IsAncestorOf(tb))
        {
            tb.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
        }
        _isClosingOrHidden = true;
        IsHitTestVisible = false;
        return _fade.HideAsync();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);

        DesktopGlassHelper.ConfigureDesktopToolWindow(_hwnd);
        ApplyZOrder(_vm?.IsTopmost ?? false);
        if (DesktopGlassHelper.IsWindows11OrGreater)
        {
            UpdateWin11RoundedCorners();
        }
        ApplyGlassAppearance(_themeMode, _liveOpacityOverride);
    }

    protected override void OnLocationChanged(EventArgs e)
    {
        base.OnLocationChanged(e);
        UpdateBackdropViewbox();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        UpdateContentClip();
        UpdateBackdropViewbox();
        if (DesktopGlassHelper.IsWindows11OrGreater)
        {
            UpdateWin11RoundedCorners();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateContentClip();
        UpdateBackdropViewbox();
        if (DesktopGlassHelper.IsWindows11OrGreater)
        {
            UpdateWin11RoundedCorners();
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowProgrammaticClose && _vm is not null)
        {
            e.Cancel = true;
            if (_isClosingOrHidden) return;
            _vm.SaveNoteContent();
            if (_vm.HideCardCommand.CanExecute(null))
            {
                _vm.HideCardCommand.Execute(null);
            }
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && !AllowProgrammaticClose && !_isClosingOrHidden)
        {
            Dispatcher.BeginInvoke(EnsureDesktopVisibilityAndLayer);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosingOrHidden = true;
        _fade.Stop();
        if (_vm is not null)
        {
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        _hwnd = IntPtr.Zero;
        _desktopOwnerHwnd = IntPtr.Zero;
        base.OnClosed(e);
    }

    public void UpdateWallpaperBackdrop(BitmapSource? backdrop)
    {
        BackdropBrush.ImageSource = backdrop;
        UpdateBackdropViewbox();
        ApplyGlassAppearance(_themeMode, _liveOpacityOverride);
    }

    public void SetLiveOpacity(double opacity)
    {
        _liveOpacityOverride = Math.Clamp(opacity, 0.05, 1.0);
        ApplyGlassAppearance(_themeMode, _liveOpacityOverride);
    }

    public void ClearLiveOpacityOverride()
    {
        _liveOpacityOverride = null;
    }

    public void ApplyGlassAppearance(AppThemeMode mode, double? opacityOverride = null)
    {
        _themeMode = mode;
        var o = double.IsFinite(opacityOverride ?? _vm?.GlassOpacity ?? 0.55)
            ? Math.Clamp(opacityOverride ?? _vm?.GlassOpacity ?? 0.55, 0.05, 1.0)
            : 0.55;

        var isWin11 = DesktopGlassHelper.IsWindows11OrGreater;
        if (isWin11 && _hwnd != IntPtr.Zero)
        {
            _nativeBlurActive = DesktopGlassHelper.ApplyFrostedGlass(_hwnd, mode, o, _isDragging);
            BlurredBackdropRect.Visibility = Visibility.Collapsed;
        }
        else
        {
            _nativeBlurActive = false;
            var useWallpaperBlur = !(_vm?.IsTopmost ?? false) && BackdropBrush.ImageSource is not null;
            BlurredBackdropRect.Visibility = useWallpaperBlur ? Visibility.Visible : Visibility.Collapsed;
            if (useWallpaperBlur)
            {
                BlurredBackdropRect.Opacity = Math.Clamp(o * 1.35, 0.14, 1.0);
            }
        }

        // Smooth tint opacity curve that stays genuinely airy at 10-30% and nearly solid at 100%.
        var tintOpacity = _nativeBlurActive
            ? Math.Clamp(o * 0.25, 0.03, 0.25)
            : (_vm?.IsTopmost ?? false)
                ? Math.Clamp(o, 0.06, 0.98)
                : (o <= 0.85 ? o * 0.86 : 0.731 + (o - 0.85) / 0.15 * 0.249);

        // Keep #01000000 hit-test fill on GlassFrame so low-opacity cards remain clickable.
        GlassFrame.Background = HitTestGlassBrush;

        if (mode == AppThemeMode.Light)
        {
            GlassTintLayer.Background = LightTintBrush;
            GlassTintLayer.Opacity = tintOpacity;
            GlassFrame.BorderBrush = LightGlassBorderBrush;
            GlassSheen.Background = LightGlassSheenBrush;
            GlassSheen.Opacity = 0.25 + o * 0.45;
            HeaderBar.BorderBrush = LightHeaderDividerBrush;
        }
        else
        {
            GlassTintLayer.Background = DarkTintBrush;
            GlassTintLayer.Opacity = tintOpacity;
            GlassFrame.BorderBrush = DarkGlassBorderBrush;
            GlassSheen.Background = DarkGlassSheenBrush;
            GlassSheen.Opacity = 0.25 + o * 0.45;
            HeaderBar.BorderBrush = DarkHeaderDividerBrush;
        }
    }

    public void ApplyZOrder(bool isTopmost)
    {
        if (_hwnd == IntPtr.Zero)
        {
            Topmost = isTopmost;
            return;
        }

        _isEnforcingZOrder = true;
        try
        {
            if (isTopmost)
            {
                DesktopGlassHelper.DetachDesktopOwner(_hwnd);
                _desktopOwnerHwnd = IntPtr.Zero;
                Topmost = true;
                DesktopGlassHelper.BringToTopmost(_hwnd);
            }
            else
            {
                Topmost = false;
                DesktopGlassHelper.RemoveTopmost(_hwnd);
                _desktopOwnerHwnd = DesktopGlassHelper.AttachToDesktopOwner(_hwnd, _getSiblingCardHwnds?.Invoke());
            }
        }
        finally
        {
            _isEnforcingZOrder = false;
        }

        ApplyGlassAppearance(_themeMode, _liveOpacityOverride);
    }

    public void EnsureDesktopVisibilityAndLayer()
    {
        if (_hwnd == IntPtr.Zero || _isClosingOrHidden || AllowProgrammaticClose || IsResizingOrDragging) return;

        _isEnforcingZOrder = true;
        try
        {
            if (WindowState == WindowState.Minimized || DesktopGlassHelper.IsWindowMinimized(_hwnd))
            {
                WindowState = WindowState.Normal;
                DesktopGlassHelper.ShowWindowNoActivate(_hwnd);
            }
            else if (!DesktopGlassHelper.IsWindowVisibleNative(_hwnd))
            {
                DesktopGlassHelper.ShowWindowNoActivate(_hwnd);
            }

            if (_vm is { IsTopmost: true })
            {
                DesktopGlassHelper.BringToTopmost(_hwnd);
                return;
            }

            var host = DesktopGlassHelper.FindDesktopHostWindow();
            if (host != IntPtr.Zero && (_desktopOwnerHwnd != host || DesktopGlassHelper.GetOwnerWindow(_hwnd) != host))
            {
                _desktopOwnerHwnd = DesktopGlassHelper.SetDesktopOwner(_hwnd, host);
            }
            if (_requestLayerReassert is not null)
            {
                _isEnforcingZOrder = false;
                _requestLayerReassert();
            }
            else
            {
                DesktopGlassHelper.PlaceAboveDesktopHost(_hwnd, _desktopOwnerHwnd, _getSiblingCardHwnds?.Invoke());
            }
        }
        finally
        {
            _isEnforcingZOrder = false;
        }
    }

    private void GlassContent_OnSizeChanged(object sender, SizeChangedEventArgs e) => UpdateContentClip();

    private void UpdateContentClip()
    {
        if (GlassContent.ActualWidth <= 0 || GlassContent.ActualHeight <= 0) return;
        _contentClip.Rect = new Rect(0, 0, GlassContent.ActualWidth, GlassContent.ActualHeight);
        _contentClip.RadiusX = InnerCornerRadiusDip;
        _contentClip.RadiusY = InnerCornerRadiusDip;
        GlassContent.Clip = _contentClip;
    }

    private void UpdateBackdropViewbox()
    {
        if (BackdropBrush.ImageSource is null || ActualWidth <= 0 || ActualHeight <= 0) return;
        var screenW = Math.Max(1.0, SystemParameters.PrimaryScreenWidth);
        var screenH = Math.Max(1.0, SystemParameters.PrimaryScreenHeight);
        var vx = Left / screenW;
        var vy = Top / screenH;
        var vw = ActualWidth / screenW;
        var vh = ActualHeight / screenH;
        BackdropBrush.Viewbox = new Rect(vx, vy, vw, vh);
    }

    private void UpdateWin11RoundedCorners()
    {
        if (_hwnd == IntPtr.Zero || ActualWidth <= 0 || ActualHeight <= 0) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        var pxW = (int)Math.Ceiling(ActualWidth * dpi.DpiScaleX);
        var pxH = (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY);
        DesktopGlassHelper.ApplyRoundedCorners(_hwnd, pxW, pxH, 14, dpi.DpiScaleX, dpi.DpiScaleY);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm is null) return;
        if (e.PropertyName == nameof(DesktopCardWindowViewModel.IsTopmost))
        {
            ApplyZOrder(_vm.IsTopmost);
        }
        else if (e.PropertyName == nameof(DesktopCardWindowViewModel.GlassOpacity))
        {
            _liveOpacityOverride = null;
            ApplyGlassAppearance(_themeMode);
        }
    }

    private void HeaderBar_OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || _vm.IsLocked || e.ChangedButton != MouseButton.Left) return;
        if (e.OriginalSource is DependencyObject dep && IsInsideInteractiveControl(dep))
        {
            return;
        }

        _isDragging = true;
        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // Ignore drag cancel
        }
        finally
        {
            _isDragging = false;
            if (!_vm.IsTopmost && _hwnd != IntPtr.Zero)
            {
                if (_requestLayerReassert is not null)
                {
                    _requestLayerReassert();
                }
                else
                {
                    _isEnforcingZOrder = true;
                    try
                    {
                        DesktopGlassHelper.PlaceAboveDesktopHost(_hwnd, _desktopOwnerHwnd, _getSiblingCardHwnds?.Invoke());
                    }
                    finally
                    {
                        _isEnforcingZOrder = false;
                    }
                }
            }
            ClampAndPersistBounds();
            UpdateBackdropViewbox();
        }
    }

    private void ResizeThumb_OnDragStarted(object sender, DragStartedEventArgs e)
    {
        if (_vm is null || _vm.IsLocked) return;
        _isResizing = true;
        _resizeStartWidth = ActualWidth > 0 ? ActualWidth : Width;
        _resizeStartHeight = ActualHeight > 0 ? ActualHeight : Height;
        _hasResizeStartCursor = DesktopGlassHelper.TryGetCursorPos(out _resizeStartCursorX, out _resizeStartCursorY);
    }

    private void ResizeThumb_OnDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_vm is null || _vm.IsLocked) return;
        double targetWidth;
        double targetHeight;
        if (_hasResizeStartCursor && DesktopGlassHelper.TryGetCursorPos(out var curX, out var curY))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var dx = (curX - _resizeStartCursorX) / Math.Max(0.5, dpi.DpiScaleX);
            var dy = (curY - _resizeStartCursorY) / Math.Max(0.5, dpi.DpiScaleY);
            targetWidth = _resizeStartWidth + dx;
            targetHeight = _resizeStartHeight + dy;
        }
        else
        {
            targetWidth = Width + e.HorizontalChange;
            targetHeight = Height + e.VerticalChange;
        }
        Width = Math.Clamp(targetWidth, 220, 1200);
        Height = Math.Clamp(targetHeight, 150, 900);
        UpdateBackdropViewbox();
    }

    private void ResizeThumb_OnDragCompleted(object sender, DragCompletedEventArgs e)
    {
        _isResizing = false;
        _hasResizeStartCursor = false;
        if (_vm is null || _vm.IsLocked) return;
        if (!_vm.IsTopmost && _hwnd != IntPtr.Zero)
        {
            if (_requestLayerReassert is not null)
            {
                _requestLayerReassert();
            }
            else
            {
                _isEnforcingZOrder = true;
                try
                {
                    DesktopGlassHelper.PlaceAboveDesktopHost(_hwnd, _desktopOwnerHwnd, _getSiblingCardHwnds?.Invoke());
                }
                finally
                {
                    _isEnforcingZOrder = false;
                }
            }
        }
        ClampAndPersistBounds();
    }

    private void NoteTextBox_OnLostFocus(object sender, RoutedEventArgs e)
    {
        _vm?.SaveNoteContent();
    }

    private void ClampAndPersistBounds()
    {
        if (_vm is null) return;
        var minLeft = SystemParameters.VirtualScreenLeft - Width + 60;
        var maxLeft = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 60;
        var minTop = SystemParameters.VirtualScreenTop;
        var maxTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40;
        Left = Math.Clamp(Left, minLeft, maxLeft);
        Top = Math.Clamp(Top, minTop, maxTop);
        _vm.SaveBounds(Left, Top, Width, Height);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == DesktopGlassHelper.WM_SYSCOMMAND &&
            (wParam.ToInt64() & 0xFFF0) == DesktopGlassHelper.SC_MINIMIZE)
        {
            // Prevent Win+D / Win+M from minimizing desktop cards.
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == DesktopGlassHelper.WM_SIZE &&
            (int)wParam == DesktopGlassHelper.SIZE_MINIMIZED &&
            !AllowProgrammaticClose &&
            !_isClosingOrHidden)
        {
            Dispatcher.BeginInvoke(EnsureDesktopVisibilityAndLayer);
        }

        if (msg == DesktopGlassHelper.WM_SHOWWINDOW &&
            wParam == IntPtr.Zero &&
            lParam != IntPtr.Zero &&
            !AllowProgrammaticClose &&
            !_isClosingOrHidden)
        {
            // Block shell-initiated hide (SW_PARENTCLOSING / SW_OTHERZOOM) so cards stay on desktop.
            handled = true;
            Dispatcher.BeginInvoke(EnsureDesktopVisibilityAndLayer);
            return IntPtr.Zero;
        }

        if (msg == DesktopGlassHelper.WM_SETTINGCHANGE)
        {
            _backdropService?.RequestRefresh();
        }

        if (msg == DesktopGlassHelper.WM_WINDOWPOSCHANGING && !_isEnforcingZOrder)
        {
            var blockHide = !AllowProgrammaticClose && !_isClosingOrHidden;
            var blockZOrderRaise = _vm is { IsTopmost: false };
            if (blockHide || blockZOrderRaise)
            {
                DesktopGlassHelper.KeepAtBottomOnWindowPosChanging(lParam, blockHide, blockZOrderRaise);
            }
            if (blockZOrderRaise && _desktopOwnerHwnd != IntPtr.Zero && !DesktopGlassHelper.IsWindowValid(_desktopOwnerHwnd))
            {
                _desktopOwnerHwnd = IntPtr.Zero;
                Dispatcher.BeginInvoke(() =>
                {
                    if (_isClosingOrHidden || AllowProgrammaticClose || _hwnd == IntPtr.Zero) return;
                    if (_requestLayerReassert is not null) _requestLayerReassert();
                    else EnsureDesktopVisibilityAndLayer();
                });
            }
        }

        return IntPtr.Zero;
    }

    private static bool IsInsideInteractiveControl(DependencyObject source)
    {
        DependencyObject? cur = source;
        while (cur is not null)
        {
            if (cur is ButtonBase or System.Windows.Controls.TextBox)
            {
                return true;
            }
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static readonly SolidColorBrush HitTestGlassBrush = FreezeBrush(Color.FromArgb(1, 0, 0, 0));
    private static readonly SolidColorBrush LightTintBrush = FreezeBrush(Color.FromRgb(250, 251, 253));
    private static readonly SolidColorBrush DarkTintBrush = FreezeBrush(Color.FromRgb(16, 18, 24));
    private static readonly SolidColorBrush LightHeaderDividerBrush = FreezeBrush(Color.FromArgb(24, 20, 24, 34));
    private static readonly SolidColorBrush DarkHeaderDividerBrush = FreezeBrush(Color.FromArgb(22, 255, 255, 255));
    private static readonly LinearGradientBrush LightGlassBorderBrush = FreezeLinear(
        Color.FromArgb(150, 255, 255, 255),
        Color.FromArgb(46, 20, 24, 34));
    private static readonly LinearGradientBrush DarkGlassBorderBrush = FreezeLinear(
        Color.FromArgb(62, 255, 255, 255),
        Color.FromArgb(20, 255, 255, 255));
    private static readonly LinearGradientBrush LightGlassSheenBrush = FreezeLinear(
        Color.FromArgb(36, 255, 255, 255),
        Color.FromArgb(0, 255, 255, 255));
    private static readonly LinearGradientBrush DarkGlassSheenBrush = FreezeLinear(
        Color.FromArgb(22, 255, 255, 255),
        Color.FromArgb(0, 255, 255, 255));

    private static SolidColorBrush FreezeBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static LinearGradientBrush FreezeLinear(Color top, Color bottom)
    {
        var b = new LinearGradientBrush(top, bottom, new Point(0, 0), new Point(0, 1));
        b.Freeze();
        return b;
    }
}
