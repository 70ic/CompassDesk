using System.ComponentModel;
using System.IO;
using System.Windows;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.App.Services;
using CompassDesk.App.Themes;
using CompassDesk.App.ViewModels;
using CompassDesk.App.Windows;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App;

public partial class App : Application
{
    private WorkspaceHost? _host;
    private MainViewModel? _mainViewModel;
    private MainWindow? _mainWindow;
    private FadeTransition? _mainFade;
    private DesktopCardWindowManager? _cardWindowManager;
    private SystemTrayService? _trayService;
    private TrayMenuWindow? _activeTrayMenu;
    private IDisposable? _languageSub;
    private IDisposable? _cardsTraySub;
    private bool _isExplicitExit;
    private bool _allowClose;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var isSmokeTest = e.Args.Any(a => string.Equals(a, "--smoke-test", StringComparison.OrdinalIgnoreCase));
        var dataDirOverride = ParseArgValue(e.Args, "--data-dir");

        DispatcherUnhandledException += (_, args) =>
        {
            _host?.HostLogger.Fatal(args.Exception, "UI 线程发生未捕获异常");
            if (!isSmokeTest)
            {
                MessageBox.Show(
                    Loc.F("common.unhandledException", args.Exception.Message),
                    Loc.F("common.errorTitle", "CompassDesk rc0.1.0"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            args.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                _host?.HostLogger.Fatal(ex, "AppDomain 发生致命未捕获异常");
            }
        };

        try
        {
            _host = new WorkspaceHost(dataDirectoryOverride: dataDirOverride);
            AsyncRelayCommand.UnhandledExceptionHandler = ex =>
                _host?.HostLogger.Error(ex, "异步命令执行未捕获异常");
            await _host.StartAsync(runInitialIndexRebuild: !isSmokeTest);
            Loc.Instance.Attach(_host.Localization, Dispatcher);

            if (isSmokeTest)
            {
                await RunSmokeTestAndExitAsync(_host);
                return;
            }

            var config = _host.ConfigService.Current;
            ThemeManager.ApplyTheme(config.Theme, config.AccentHex, animate: false);

            _mainViewModel = new MainViewModel(_host, Dispatcher);
            var window = new MainWindow { DataContext = _mainViewModel, Opacity = 0 };
            _mainWindow = window;
            _mainFade = new FadeTransition(window);
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            _cardWindowManager = new DesktopCardWindowManager(_host, Dispatcher, moduleId =>
            {
                RestoreMainWindow();
                _mainViewModel?.NavigateToModule(moduleId);
            });
            _cardWindowManager.SyncAllWindows();

            _trayService = new SystemTrayService(_host.Diagnostics.CreateZoneLogger("Tray"), Loc.T("tray.tooltip"));
            _trayService.OpenMainWindowRequested += () => Dispatcher.InvokeAsync(RestoreMainWindow);
            _trayService.ContextMenuRequested += (x, y) => Dispatcher.InvokeAsync(() => ShowTrayMenu(x, y));
            _languageSub = _host.EventBus.Subscribe<LanguageChangedEvent>(_ =>
                Dispatcher.InvokeAsync(() => _trayService?.UpdateTooltip(Loc.T("tray.tooltip"))));
            _cardsTraySub = _host.EventBus.Subscribe<DesktopCardsChangedEvent>(_ =>
                Dispatcher.InvokeAsync(SyncTrayIconVisibility));

            SyncTrayIconVisibility();

            window.Closing += OnMainWindowClosing;

            window.Closed += async (_, _) =>
            {
                try
                {
                    await CleanupAsync();
                }
                finally
                {
                    Shutdown();
                }
            };
            window.Show();
            _mainFade.Show();
        }
        catch (Exception ex)
        {
            _host?.HostLogger.Fatal(ex, "CompassDesk 启动失败");
            if (isSmokeTest)
            {
                Console.Error.WriteLine($"SMOKE TEST FAILED: {ex}");
                Shutdown(1);
                return;
            }

            MessageBox.Show(Loc.F("common.startupFailed", ex.Message), "CompassDesk rc0.1.0", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async void OnMainWindowClosing(object? sender, CancelEventArgs args)
    {
        if (_allowClose || Dispatcher.HasShutdownStarted) return;
        args.Cancel = true;
        if (_isExplicitExit || _mainWindow is not { } window || _mainFade is null) return;
        if (_cardWindowManager is not { HasVisibleCards: true })
        {
            ExitApplication();
            return;
        }

        if (_mainFade.IsHiding) return;
        try
        {
            _trayService?.Show();
            if (!await _mainFade.HideAsync()) return;
            await System.Windows.Threading.Dispatcher.Yield();
            if (_allowClose || _isExplicitExit || Dispatcher.HasShutdownStarted || !_mainFade.IsHiding) return;
            window.Hide();
            _mainViewModel?.SetWindowMinimized(true);
            _host?.HostLogger.Information("主窗口已收起到系统托盘，桌面卡片继续显示。");
        }
        catch (Exception ex)
        {
            _host?.HostLogger.Warning(ex, "收起主窗口到托盘失败。");
        }
    }

    private void RestoreMainWindow()
    {
        if (_isExplicitExit || _mainWindow is null) return;
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        _mainFade?.Show();
        _mainViewModel?.SetWindowMinimized(false);
        _mainWindow.Activate();
    }

    private void OpenModuleInMainWindow(string moduleId)
    {
        RestoreMainWindow();
        _mainViewModel?.NavigateToModule(moduleId);
    }

    private void SyncTrayIconVisibility()
    {
        // Show the tray icon whenever desktop cards are visible; never hide it while main window is hidden.
        if (_cardWindowManager is { HasVisibleCards: true })
        {
            _trayService?.Show();
        }
    }

    private void ToggleFocusFromTray()
    {
        if (_host?.FocusService is not { } focus) return;
        var snap = focus.CurrentSnapshot;
        if (snap.Phase == FocusPhase.Paused)
        {
            focus.Resume();
        }
        else if (snap.Phase == FocusPhase.Idle)
        {
            focus.Start();
        }
        else
        {
            focus.Pause();
        }
    }

    private void ShowTrayMenu(int cursorPxX, int cursorPxY)
    {
        if (_isExplicitExit) return;
        if (_activeTrayMenu is { } prev)
        {
            _activeTrayMenu = null;
            try { prev.Close(); } catch { /* Ignore */ }
        }

        var context = new TrayMenuContext
        {
            GetFocusSnapshot = () => _host?.FocusService?.CurrentSnapshot,
            GetVisibleCardCount = () => _cardWindowManager?.VisibleCardCount ?? 0,
            OpenMainWindow = RestoreMainWindow,
            OpenModule = OpenModuleInMainWindow,
            ShowAllCards = () =>
            {
                if (_host?.DesktopCardService is { } svc) _ = svc.SetAllVisibleAsync(true);
            },
            HideAllCards = () =>
            {
                if (_host?.DesktopCardService is { } svc) _ = svc.SetAllVisibleAsync(false);
            },
            ToggleFocus = ToggleFocusFromTray,
            ToggleTheme = () => _mainViewModel?.SettingsVm.ToggleTheme(),
            TrimMemoryAsync = () => _mainViewModel is not null
                ? _mainViewModel.TrimMemorySafelyFromTrayAsync()
                : Task.FromResult<MemoryCleanupResult?>(null),
            ExitApplication = ExitApplication
        };

        var menu = new TrayMenuWindow(context);
        _activeTrayMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(_activeTrayMenu, menu))
            {
                _activeTrayMenu = null;
            }
        };
        menu.ShowAtCursor(cursorPxX, cursorPxY);
    }

    private async void ExitApplication()
    {
        if (_isExplicitExit) return;
        _isExplicitExit = true;
        // Closing 中不能同步再次 Close。主窗口和卡片同时淡出。
        await System.Windows.Threading.Dispatcher.Yield();
        if (_mainWindow is not null)
        {
            _mainWindow.IsHitTestVisible = false;
            var fades = Task.WhenAll(_mainFade?.HideAsync() ?? Task.CompletedTask,
                _cardWindowManager?.FadeOutForShutdownAsync() ?? Task.CompletedTask);
            await Task.WhenAny(fades, Task.Delay(600));
            _allowClose = true;
            try
            {
                _mainWindow.Close();
                return;
            }
            catch (Exception ex)
            {
                _host?.HostLogger.Warning(ex, "关闭主窗口失败，直接清理退出。");
            }
        }
        try
        {
            await CleanupAsync();
        }
        finally
        {
            Shutdown();
        }
    }

    private async Task CleanupAsync()
    {
        _languageSub?.Dispose();
        _languageSub = null;
        _cardsTraySub?.Dispose();
        _cardsTraySub = null;
        if (_activeTrayMenu is { } menu)
        {
            _activeTrayMenu = null;
            try { menu.Close(); } catch { /* Ignore */ }
        }
        _mainFade?.Stop();
        _cardWindowManager?.Dispose();
        _cardWindowManager = null;
        _trayService?.Dispose();
        _trayService = null;
        _mainViewModel?.Dispose();
        _mainViewModel = null;
        if (_host is not null)
        {
            var host = _host;
            _host = null;
            await host.DisposeAsync();
        }
    }

    private async Task RunSmokeTestAndExitAsync(WorkspaceHost host)
    {
        var summary = host.BuildRuntimeSummary();
        host.HostLogger.Information("自检模式 (--smoke-test) 启动摘要:\n{Summary}", summary);

        var builtInLoaded = host.PluginHost.Plugins.Count(p => p.Tier == PluginTier.BuiltInModule && p.State == PluginLoadState.Loaded);
        var userLoaded = host.PluginHost.Plugins.Count(p => p.Tier != PluginTier.BuiltInModule && p.State == PluginLoadState.Loaded);
        var allModules = host.ModuleManager.GetAllModules();
        var runningModules = allModules.Count(m => m.State == ModuleLifecycleState.Running);
        var healthReports = await host.ModuleManager.CheckAllHealthAsync();
        var unhealthyCount = healthReports.Count(r => r.Status == HealthStatus.Unhealthy);
        var hasLogFiles = Directory.Exists(host.LogDirectory) &&
                          Directory.GetFiles(host.LogDirectory, "compassdesk-*.log").Length > 0 &&
                          Directory.GetFiles(host.LogDirectory, "compassdesk-*.clef").Length > 0;
        var rootLeaksModule = File.Exists(Path.Combine(host.BaseDirectory, "CompassDesk.Module.Reminders.dll"));

        if (allModules.Count < 9 || runningModules < 9 || unhealthyCount > 0 || builtInLoaded < 4 || userLoaded < 1 || !hasLogFiles || rootLeaksModule)
        {
            host.HostLogger.Error(
                "自检失败: modules={Running}/{Total} unhealthy={Unhealthy} builtIn={BuiltIn} user={User} hasLogs={HasLogs} rootLeaksModule={Leaks}",
                runningModules, allModules.Count, unhealthyCount, builtInLoaded, userLoaded, hasLogFiles, rootLeaksModule);
            await host.DisposeAsync();
            _host = null;
            Shutdown(2);
            return;
        }

        host.HostLogger.Information(
            "自检通过 (--smoke-test): CompassDesk rc0.1.0 三阶段加载验证成功（本体 5 核心模块 + Stage 2 本体模块 {BuiltIn} + Stage 3 用户扩展 {User}，健康检查全绿，根目录无模块 DLL 泄露）。",
            builtInLoaded, userLoaded);
        await host.DisposeAsync();
        _host = null;
        Shutdown(0);
    }

    private static string? ParseArgValue(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        await CleanupAsync();
        base.OnExit(e);
    }
}
