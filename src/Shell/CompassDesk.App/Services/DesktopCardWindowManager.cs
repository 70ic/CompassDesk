using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Themes;
using CompassDesk.App.ViewModels;
using CompassDesk.App.Windows;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.Services;

/// <summary>
/// Manages the lifecycle, placement, theme syncing, and live content updates
/// of all visible frosted-glass DesktopCardWindow instances.
/// </summary>
public sealed class DesktopCardWindowManager : IDisposable
{
    private readonly WorkspaceHost _host;
    private readonly Dispatcher _dispatcher;
    private readonly Action<string> _openModuleInMainWindow;
    private readonly DesktopWallpaperBackdropService _backdropService;
    private readonly DesktopGlassHelper.WinEventDelegate _winEventDelegate;
    private readonly DispatcherTimer _reassertTimer;
    private readonly DispatcherTimer _reassertFollowUpTimer;
    private readonly DispatcherTimer _watchdogTimer;
    private IntPtr _fgHook;
    private IntPtr _minHook;
    private IntPtr _deskHook;
    private bool _pendingForceLayer;
    private readonly Dictionary<string, (DesktopCardWindow Window, DesktopCardWindowViewModel Vm)> _windows =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IDisposable> _subscriptions = new();
    private bool _disposed;
    private bool _shuttingDown;

    public bool HasVisibleWindows => VisibleCardCount > 0;
    public int VisibleCardCount => _windows.Values.Count(pair => !pair.Window.IsHiding);
    public bool HasVisibleCards =>
        _host.ModuleManager.IsModuleRunning("module.desktopcards") &&
        (_host.DesktopCardService?.HasVisibleCards ?? false);

    public DesktopCardWindowManager(
        WorkspaceHost host,
        Dispatcher dispatcher,
        Action<string> openModuleInMainWindow)
    {
        _host = host;
        _dispatcher = dispatcher;
        _openModuleInMainWindow = openModuleInMainWindow;
        _backdropService = new DesktopWallpaperBackdropService(_host.Diagnostics.CreateZoneLogger("DesktopCards"));
        _backdropService.BackdropChanged += OnBackdropChanged;

        // Keep delegate rooted on this instance so GC never collects native WinEvent callback.
        _winEventDelegate = OnWinEvent;
        _reassertTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _reassertTimer.Tick += (_, _) =>
        {
            _reassertTimer.Stop();
            var force = _pendingForceLayer;
            _pendingForceLayer = false;
            ReassertAllCards(force);
        };
        _reassertFollowUpTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher);
        _reassertFollowUpTimer.Tick += (_, _) =>
        {
            _reassertFollowUpTimer.Stop();
            ReassertAllCards(forceLayer: true);
        };
        _watchdogTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(2000)
        };
        _watchdogTimer.Tick += (_, _) => ReassertAllCards(forceLayer: false);

        InstallWinEventHooks();

        _subscriptions.Add(_host.EventBus.Subscribe<DesktopCardsChangedEvent>(_ => OnUi(SyncAllWindows)));
        _subscriptions.Add(_host.EventBus.Subscribe<DesktopCardOpacityPreviewEvent>(evt => OnUi(() =>
        {
            if (_windows.TryGetValue(evt.CardId, out var pair) && !pair.Window.IsHiding)
            {
                pair.Window.SetLiveOpacity(evt.Opacity);
            }
        })));
        _subscriptions.Add(_host.EventBus.Subscribe<DesktopCardProviderContentChangedEvent>(evt => OnUi(() =>
        {
            if (_windows.TryGetValue(evt.CardId, out var pair) && !pair.Window.IsHiding)
            {
                pair.Vm.RefreshDynamicContent();
            }
        })));
        _subscriptions.Add(_host.EventBus.Subscribe<ModuleStateChangedEvent>(_ => OnUi(SyncAllWindows)));
        _subscriptions.Add(_host.EventBus.Subscribe<LanguageChangedEvent>(_ => OnUi(RefreshLanguage)));
        ThemeManager.ThemeChanged += OnThemeChanged;
    }

    public void SyncAllWindows()
    {
        if (_disposed || _shuttingDown) return;
        var allCards = _host.ModuleManager.IsModuleRunning("module.desktopcards") && _host.DesktopCardService is { } service
            ? service.GetAll()
            : Array.Empty<DesktopCardItem>();
        var visibleCards = allCards.Where(c => c.IsVisible).ToList();
        var visibleIds = visibleCards.Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 淡出期间保留原窗口，若立即重新勾选，可直接反向淡入。
        foreach (var existingId in _windows.Keys.ToList())
        {
            if (!visibleIds.Contains(existingId))
            {
                var (win, _) = _windows[existingId];
                if (!win.IsHiding) HideCard(existingId, win);
            }
        }

        // Open or update visible cards
        int slotIndex = 0;
        bool createdAny = false;
        foreach (var card in visibleCards)
        {
            if (_windows.TryGetValue(card.Id, out var existing))
            {
                existing.Vm.ApplyModel(card);
                if (!existing.Window.IsResizingOrDragging)
                {
                    if (Math.Abs(existing.Window.Width - card.Width) > 1.0) existing.Window.Width = card.Width;
                    if (Math.Abs(existing.Window.Height - card.Height) > 1.0) existing.Window.Height = card.Height;
                    if (card.Left.HasValue && card.Top.HasValue && double.IsFinite(card.Left.Value) && double.IsFinite(card.Top.Value))
                    {
                        if (Math.Abs(existing.Window.Left - card.Left.Value) > 1.0) existing.Window.Left = card.Left.Value;
                        if (Math.Abs(existing.Window.Top - card.Top.Value) > 1.0) existing.Window.Top = card.Top.Value;
                    }
                }
                existing.Window.ClearLiveOpacityOverride();
                existing.Window.ApplyGlassAppearance(ThemeManager.CurrentMode);
                if (existing.Window.Topmost != card.IsTopmost)
                {
                    existing.Window.ApplyZOrder(card.IsTopmost);
                }
                existing.Vm.RefreshDynamicContent();
                if (existing.Window.IsHiding) existing.Window.ShowCard();
                slotIndex++;
                continue;
            }

            var vm = new DesktopCardWindowViewModel(_host, card, _openModuleInMainWindow);
            var window = new DesktopCardWindow(
                vm,
                _backdropService,
                GetActiveCardHwnds,
                () => ReassertAllCards(forceLayer: false))
            {
                Width = card.Width,
                Height = card.Height
            };

            var (left, top) = ResolveInitialPosition(card, slotIndex);
            window.Left = left;
            window.Top = top;
            window.UpdateWallpaperBackdrop(_backdropService.BlurredBackdrop);
            _windows[card.Id] = (window, vm);
            window.ShowCard();
            createdAny = true;
            slotIndex++;
        }

        if (createdAny && visibleCards.Count > 1)
        {
            ReassertAllCards(forceLayer: false);
        }

        if (visibleCards.Count > 0)
        {
            if (!_watchdogTimer.IsEnabled) _watchdogTimer.Start();
        }
        else
        {
            if (_watchdogTimer.IsEnabled) _watchdogTimer.Stop();
        }
    }

    private async void HideCard(string id, DesktopCardWindow window)
    {
        if (!await window.FadeOutAsync()) return;
        // 无动画时也等本次 Closing 和同步通知返回后再销毁窗口。
        await Dispatcher.Yield(DispatcherPriority.Normal);
        if (_disposed || _shuttingDown || !window.IsHiding ||
            !_windows.TryGetValue(id, out var current) || current.Window != window) return;

        current.Vm.SaveNoteContent();
        _windows.Remove(id);
        window.AllowProgrammaticClose = true;
        try { window.Close(); } catch { /* 与退出流程竞争时忽略 */ }
    }

    private void RefreshLanguage()
    {
        if (_disposed || _shuttingDown) return;
        foreach (var (window, vm) in _windows.Values)
        {
            if (!window.IsHiding) vm.RefreshLanguage();
        }
    }

    private void OnBackdropChanged(BitmapSource? backdrop)
    {
        OnUi(() =>
        {
            foreach (var (win, _) in _windows.Values)
            {
                win.UpdateWallpaperBackdrop(backdrop);
            }
        });
    }

    private void OnThemeChanged(AppThemeMode mode)
    {
        OnUi(() =>
        {
            foreach (var (win, _) in _windows.Values)
            {
                win.ApplyGlassAppearance(mode);
            }
        });
    }

    internal Task FadeOutForShutdownAsync()
    {
        _shuttingDown = true;
        StopWindowTimers();
        return Task.WhenAll(_windows.Values.Select(pair => pair.Window.FadeOutAsync()));
    }

    private void StopWindowTimers()
    {
        _watchdogTimer.Stop();
        _reassertTimer.Stop();
        _reassertFollowUpTimer.Stop();
    }

    private void CloseAllWindowsInternal()
    {
        foreach (var (win, vm) in _windows.Values.ToList())
        {
            try
            {
                vm.SaveNoteContent();
                win.AllowProgrammaticClose = true;
                win.Close();
            }
            catch
            {
                // Ignore shutdown close error
            }
        }
        _windows.Clear();
    }

    private IReadOnlyCollection<IntPtr> GetActiveCardHwnds()
    {
        if (_windows.Count == 0) return Array.Empty<IntPtr>();
        var list = new List<IntPtr>(_windows.Count);
        foreach (var (win, _) in _windows.Values)
        {
            if (win.WindowHandle != IntPtr.Zero)
            {
                list.Add(win.WindowHandle);
            }
        }
        return list;
    }

    private bool IsOwnCardHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        foreach (var (win, _) in _windows.Values)
        {
            if (win.WindowHandle == hwnd) return true;
        }
        return false;
    }

    private void InstallWinEventHooks()
    {
        void Install()
        {
            if (_disposed) return;
            _fgHook = DesktopGlassHelper.InstallWinEventHook(DesktopGlassHelper.EVENT_SYSTEM_FOREGROUND, _winEventDelegate);
            _minHook = DesktopGlassHelper.InstallWinEventHook(DesktopGlassHelper.EVENT_SYSTEM_MINIMIZESTART, _winEventDelegate);
            _deskHook = DesktopGlassHelper.InstallWinEventHook(DesktopGlassHelper.EVENT_SYSTEM_DESKTOPSWITCH, _winEventDelegate);
        }

        if (_dispatcher.CheckAccess()) Install();
        else _dispatcher.InvokeAsync(Install);
    }

    private void RemoveWinEventHooks()
    {
        DesktopGlassHelper.RemoveWinEventHook(_fgHook);
        DesktopGlassHelper.RemoveWinEventHook(_minHook);
        DesktopGlassHelper.RemoveWinEventHook(_deskHook);
        _fgHook = IntPtr.Zero;
        _minHook = IntPtr.Zero;
        _deskHook = IntPtr.Zero;
    }

    private void OnWinEvent(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        if (_disposed || _shuttingDown || _windows.Count == 0) return;

        if (eventType == DesktopGlassHelper.EVENT_SYSTEM_FOREGROUND)
        {
            if (DesktopGlassHelper.IsDesktopHostClass(hwnd))
            {
                ScheduleReassert(delayMs: 40, followUpMs: 180, forceLayer: true);
            }
            else if (!IsOwnCardHwnd(hwnd))
            {
                ScheduleReassert(delayMs: 90, followUpMs: 240, forceLayer: false);
            }
        }
        else if (eventType is DesktopGlassHelper.EVENT_SYSTEM_MINIMIZESTART or DesktopGlassHelper.EVENT_SYSTEM_DESKTOPSWITCH)
        {
            ScheduleReassert(delayMs: 40, followUpMs: 180, forceLayer: true);
        }
    }

    private void ScheduleReassert(int delayMs, int followUpMs, bool forceLayer)
    {
        if (_disposed) return;
        _pendingForceLayer |= forceLayer;
        _reassertTimer.Stop();
        _reassertTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _reassertTimer.Start();

        if (followUpMs > 0)
        {
            _reassertFollowUpTimer.Stop();
            _reassertFollowUpTimer.Interval = TimeSpan.FromMilliseconds(followUpMs);
            _reassertFollowUpTimer.Start();
        }
    }

    private void ReassertAllCards(bool forceLayer)
    {
        if (_disposed || _shuttingDown || _windows.Count == 0) return;
        var host = DesktopGlassHelper.FindDesktopHostWindow();
        var allCardHwnds = GetActiveCardHwnds();
        var nonTopmost = new List<DesktopCardWindow>();
        var nonTopmostHwnds = new List<IntPtr>();
        var needsGroupFix = forceLayer;

        foreach (var (win, _) in _windows.Values.ToList())
        {
            if (win.IsHiding || win.IsResizingOrDragging) continue;
            var hwnd = win.WindowHandle;
            if (hwnd == IntPtr.Zero) continue;

            if (win.IsCardTopmost)
            {
                if (win.WindowState == WindowState.Minimized ||
                    DesktopGlassHelper.IsWindowMinimized(hwnd) ||
                    !DesktopGlassHelper.IsWindowVisibleNative(hwnd))
                {
                    win.EnsureDesktopVisibilityAndLayer();
                }
                else
                {
                    DesktopGlassHelper.BringToTopmost(hwnd);
                }
                continue;
            }

            if (win.WindowState == WindowState.Minimized ||
                DesktopGlassHelper.IsWindowMinimized(hwnd) ||
                !DesktopGlassHelper.IsWindowVisibleNative(hwnd))
            {
                win.SetEnforcingZOrder(true);
                try
                {
                    if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
                    DesktopGlassHelper.ShowWindowNoActivate(hwnd);
                }
                finally
                {
                    win.SetEnforcingZOrder(false);
                }
                needsGroupFix = true;
            }

            if (host != IntPtr.Zero &&
                (win.DesktopOwnerHandle != host || DesktopGlassHelper.GetOwnerWindow(hwnd) != host))
            {
                win.DesktopOwnerHandle = DesktopGlassHelper.SetDesktopOwner(hwnd, host);
                needsGroupFix = true;
            }

            nonTopmost.Add(win);
            nonTopmostHwnds.Add(hwnd);
        }

        if (nonTopmost.Count == 0) return;

        if (!needsGroupFix)
        {
            var anchor = DesktopGlassHelper.ResolveDesktopLayerAnchor(host, allCardHwnds);
            foreach (var hwnd in nonTopmostHwnds)
            {
                if ((host != IntPtr.Zero && !DesktopGlassHelper.IsWindowAbove(hwnd, host)) ||
                    (anchor != IntPtr.Zero && !DesktopGlassHelper.IsWindowAbove(anchor, hwnd)))
                {
                    needsGroupFix = true;
                    break;
                }
            }
        }

        if (!needsGroupFix) return;

        foreach (var win in nonTopmost) win.SetEnforcingZOrder(true);
        try
        {
            DesktopGlassHelper.PlaceGroupAboveDesktopHost(nonTopmostHwnds, host, allCardHwnds);
        }
        finally
        {
            foreach (var win in nonTopmost) win.SetEnforcingZOrder(false);
        }
    }

    private static (double Left, double Top) ResolveInitialPosition(DesktopCardItem card, int slotIndex)
    {
        if (card.Left.HasValue && card.Top.HasValue && double.IsFinite(card.Left.Value) && double.IsFinite(card.Top.Value))
        {
            var minLeft = SystemParameters.VirtualScreenLeft - card.Width + 60;
            var maxLeft = SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 60;
            var minTop = SystemParameters.VirtualScreenTop;
            var maxTop = SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 40;
            return (Math.Clamp(card.Left.Value, minLeft, maxLeft), Math.Clamp(card.Top.Value, minTop, maxTop));
        }

        var work = SystemParameters.WorkArea;
        const double margin = 24;
        const double gap = 16;
        var col = slotIndex / 3;
        var row = slotIndex % 3;
        var left = work.Right - margin - card.Width - col * (card.Width + gap);
        var top = work.Top + margin + row * (card.Height + gap);
        if (top + card.Height > work.Bottom - margin)
        {
            top = Math.Max(work.Top + margin, work.Bottom - margin - card.Height);
        }
        left = Math.Max(work.Left + margin, left);
        return (left, top);
    }

    private void OnUi(Action action)
    {
        if (_disposed || _shuttingDown || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        if (_dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _dispatcher.InvokeAsync(action);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWindowTimers();
        RemoveWinEventHooks();
        ThemeManager.ThemeChanged -= OnThemeChanged;
        _backdropService.BackdropChanged -= OnBackdropChanged;
        _backdropService.Dispose();
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
        CloseAllWindowsInternal();
    }
}
