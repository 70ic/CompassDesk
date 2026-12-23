using System.IO;
using System.Windows;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.App.Themes;
using CompassDesk.App.ViewModels;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App;

public partial class App : Application
{
    private WorkspaceHost? _host;
    private MainViewModel? _mainViewModel;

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
                    Loc.F("common.errorTitle", "CompassDesk α1.0"),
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
            var window = new MainWindow { DataContext = _mainViewModel };
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            window.Closed += async (_, _) =>
            {
                try
                {
                    _mainViewModel.Dispose();
                    _mainViewModel = null;
                    await _host.DisposeAsync();
                }
                finally
                {
                    Shutdown();
                }
            };
            window.Show();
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

            MessageBox.Show(Loc.F("common.startupFailed", ex.Message), "CompassDesk α1.0", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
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

        if (allModules.Count < 8 || runningModules < 8 || unhealthyCount > 0 || builtInLoaded < 3 || userLoaded < 1 || !hasLogFiles || rootLeaksModule)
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
            "自检通过 (--smoke-test): CompassDesk α1.0 三阶段加载验证成功（本体 5 核心模块 + Stage 2 本体模块 {BuiltIn} + Stage 3 用户扩展 {User}，健康检查全绿，根目录无模块 DLL 泄露）。",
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
        _mainViewModel?.Dispose();
        if (_host is not null)
        {
            await _host.DisposeAsync();
        }
        base.OnExit(e);
    }
}
