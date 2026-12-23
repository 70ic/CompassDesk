using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using CompassDesk.Contracts;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using CompassDesk.Core.Config;
using CompassDesk.Core.Events;
using CompassDesk.Core.Localization;
using CompassDesk.Core.Modularity;
using CompassDesk.Core.Plugins;
using CompassDesk.Diagnostics;
using Serilog;

namespace CompassDesk.App.Bootstrap;

public sealed class ShellCoreModule : IWorkspaceModule
{
    private readonly Func<Task<ModuleHealthReport>>? _customHealthCheck;
    private ILocalizationService? _localization;

    public ModuleDescriptor Descriptor { get; }

    public ShellCoreModule(
        string moduleId,
        string displayName,
        string description,
        string iconGlyph,
        int defaultOrder,
        IReadOnlyList<string>? providedCapabilities = null,
        Func<Task<ModuleHealthReport>>? customHealthCheck = null)
    {
        _customHealthCheck = customHealthCheck;
        Descriptor = new ModuleDescriptor
        {
            ModuleId = moduleId,
            DisplayName = displayName,
            Version = AppMetadata.DisplayVersion,
            Category = ModuleCategory.Core,
            Description = description,
            IconGlyph = iconGlyph,
            DefaultOrder = defaultOrder,
            IsCoreModule = true,
            ProvidedCapabilities = providedCapabilities ?? Array.Empty<string>()
        };
    }

    public void ConfigureServices(IServiceRegistry services, IModuleContext context) { }
    public Task InitializeAsync(IModuleContext context, CancellationToken ct = default)
    {
        _localization = context.Services.GetService<ILocalizationService>();
        return Task.CompletedTask;
    }
    public Task StartAsync(IModuleContext context, CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync(IModuleContext context, CancellationToken ct = default) => Task.CompletedTask;
    public Task ShutdownAsync(IModuleContext context, CancellationToken ct = default) => Task.CompletedTask;

    public Task<ModuleHealthReport> CheckHealthAsync(CancellationToken ct = default)
    {
        if (_customHealthCheck is not null)
        {
            return _customHealthCheck();
        }

        return Task.FromResult(new ModuleHealthReport
        {
            ModuleId = Descriptor.ModuleId,
            Status = HealthStatus.Healthy,
            Summary = _localization?.Get("health.core.ok") ?? "核心宿主模块运行正常"
        });
    }
}

/// <summary>
/// CompassDesk α0.2 三阶段动态加载宿主装配根：
/// Stage 1: 加载本体核心与核心管理模块
/// Stage 2: 从 plugins/ 动态加载官方本体模块 (BuiltInModule)
/// Stage 3: 从 plugins/ 动态加载用户自定义模块 (UserModule) 与插件 (UserPlugin)
/// </summary>
public sealed class WorkspaceHost : IAsyncDisposable
{
    private readonly CancellationTokenSource _shutdown = new();
    private readonly IDisposable _alertSubscription;
    private Task _initialIndex = Task.CompletedTask;
    private int _disposed;

    internal ConcurrentQueue<ReminderTriggeredEvent> PendingAlerts { get; } = new();
    internal event Action? AlertQueued;

    public string BaseDirectory { get; }
    public string DataDirectory { get; }
    public string LogDirectory { get; }
    public string PluginDirectory { get; }
    public string TranslateDirectory { get; }

    public DiagnosticsService Diagnostics { get; }
    public ServiceRegistry Services { get; }
    public InProcessEventBus EventBus { get; }
    public WorkspaceConfigService ConfigService { get; }
    public LocalizationService Localization { get; }
    public ZoneContributionRegistry ZoneContributions { get; }
    public DesktopCardRegistry DesktopCardRegistry { get; }
    public ModuleManager ModuleManager { get; }
    public PluginHostService PluginHost { get; }
    public ILogger HostLogger { get; }

    public IReminderService? ReminderService => Services.GetService<IReminderService>();
    public IFocusService? FocusService => Services.GetService<IFocusService>();
    public IWayfinderService? WayfinderService => Services.GetService<IWayfinderService>();
    public IDesktopCardService? DesktopCardService => Services.GetService<IDesktopCardService>();

    public WorkspaceHost(string? baseDirectory = null, string? dataDirectoryOverride = null)
    {
        BaseDirectory = Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory);
        DataDirectory = string.IsNullOrWhiteSpace(dataDirectoryOverride)
            ? Path.Combine(BaseDirectory, "data")
            : Path.GetFullPath(dataDirectoryOverride);
        LogDirectory = Path.Combine(DataDirectory, "logs");
        PluginDirectory = Path.Combine(BaseDirectory, "plugins");
        TranslateDirectory = Path.Combine(BaseDirectory, "translate");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(PluginDirectory);
        Directory.CreateDirectory(TranslateDirectory);

        Diagnostics = new DiagnosticsService(LogDirectory, "Information", setAsGlobalLogger: true);
        HostLogger = Diagnostics.CreateZoneLogger("Host");
        Services = new ServiceRegistry(Diagnostics.CreateZoneLogger("Kernel"));
        EventBus = new InProcessEventBus(Diagnostics.CreateZoneLogger("EventBus"));
        // 调度器可能在窗口创建之前就发现到期提醒。
        _alertSubscription = EventBus.Subscribe<ReminderTriggeredEvent>(evt =>
        {
            PendingAlerts.Enqueue(evt);
            AlertQueued?.Invoke();
        });
        ConfigService = new WorkspaceConfigService(DataDirectory, EventBus, Diagnostics.CreateZoneLogger("Config"));
        Localization = new LocalizationService(TranslateDirectory, EventBus, Diagnostics.CreateZoneLogger("Localization"));
        ZoneContributions = new ZoneContributionRegistry(Diagnostics.CreateZoneLogger("Plugins"));
        DesktopCardRegistry = new DesktopCardRegistry(EventBus, Diagnostics.CreateZoneLogger("DesktopCards"));

        ModuleManager = new ModuleManager(
            DataDirectory,
            LogDirectory,
            Services,
            ConfigService,
            EventBus,
            Diagnostics,
            Localization);

        PluginHost = new PluginHostService(
            PluginDirectory,
            ConfigService,
            Diagnostics,
            EventBus,
            Services,
            ModuleManager,
            ZoneContributions,
            DesktopCardRegistry);

        // 注册本体核心基础设施服务
        Services.RegisterSingleton<IDiagnosticsService>(Diagnostics);
        Services.RegisterSingleton<IEventBus>(EventBus);
        Services.RegisterSingleton<IWorkspaceConfigService>(ConfigService);
        Services.RegisterSingleton<ILocalizationService>(Localization);
        Services.RegisterSingleton<IZoneContributionRegistry>(ZoneContributions);
        Services.RegisterSingleton<IDesktopCardRegistry>(DesktopCardRegistry);
        Services.RegisterSingleton<IModuleManager>(ModuleManager);
        Services.RegisterSingleton<IPluginHostService>(PluginHost);

        RegisterCoreHostModules();
    }

    private void RegisterCoreHostModules()
    {
        ModuleManager.RegisterModule(new ShellCoreModule(
            "module.overview", "工作台总览", "关键指标、提醒、专注与常用路标。", "\uE80F", 0,
            new[] { "Dashboard" }));

        ModuleManager.RegisterModule(new ShellCoreModule(
            "module.plugins", "插件扩展", "plugins/ 扩展清单与卡片。", "\uEA86", 5,
            new[] { "PluginBrowser", "TutorialLauncher" },
            customHealthCheck: () =>
            {
                var plugins = PluginHost.Plugins;
                var loaded = plugins.Count(p => p.State == PluginLoadState.Loaded);
                var failed = plugins.Count(p => p.State == PluginLoadState.Failed);
                var disabled = plugins.Count(p => p.State == PluginLoadState.Disabled);
                return Task.FromResult(new ModuleHealthReport
                {
                    ModuleId = "module.plugins",
                    Status = failed > 0 ? HealthStatus.Degraded : HealthStatus.Healthy,
                    Summary = Localization.Format("health.plugins.summary", loaded, disabled, failed)
                });
            }));

        ModuleManager.RegisterModule(new ShellCoreModule(
            "module.modules", "模块中心", "模块依赖、状态、热启停与健康检查。", "\uE74C", 6,
            new[] { "ModuleInspector", "HealthMonitor" }));

        ModuleManager.RegisterModule(new ShellCoreModule(
            "module.diagnostics", "日志排查", "Serilog 实时日志流与报告导出。", "\uE9D9", 7,
            new[] { "SerilogViewer", "DiagnosticsExport" }));

        ModuleManager.RegisterModule(new ShellCoreModule(
            "module.settings", "自定义与设置", "主题、强调色与插件设置。", "\uE713", 8,
            new[] { "ThemeSettings", "PluginSettings" }));
    }

    public async Task StartAsync(bool runInitialIndexRebuild = true, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        HostLogger.Information("===================================================");
        HostLogger.Information("[Stage 1/3] 正在启动 {Product} {Version} 本体核心 ...", AppMetadata.ProductName, AppMetadata.DisplayVersion);

        await ConfigService.LoadAsync(ct).ConfigureAwait(false);
        var config = ConfigService.Current;
        Localization.SetLanguage(config.Language);
        Diagnostics.SetMinimumLevel(config.MinimumLogLevel);

        // Stage 1: 启动本体核心模块
        await ModuleManager.BootPendingModulesAsync(ct).ConfigureAwait(false);

        // Stage 2: 从 plugins/ 动态加载并启动官方本体模块 (BuiltInModule)
        await PluginHost.LoadBuiltInModulesAsync(ct).ConfigureAwait(false);
        await ModuleManager.BootPendingModulesAsync(ct).ConfigureAwait(false);

        // Stage 3: 从 plugins/ 动态加载用户自定义模块 (UserModule) 与插件 (UserPlugin)
        await PluginHost.LoadUserExtensionsAsync(ct).ConfigureAwait(false);

        await ModuleManager.CheckAllHealthAsync(ct).ConfigureAwait(false);

        if (runInitialIndexRebuild && ModuleManager.IsModuleRunning("module.wayfinder") && WayfinderService is { } wayfinder)
        {
            _initialIndex = Task.Run(async () =>
            {
                try
                {
                    await wayfinder.RebuildIndexAsync(_shutdown.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    HostLogger.Error(ex, "后台首次构建索引异常。");
                }
            }, CancellationToken.None);
        }

        sw.Stop();
        var all = ModuleManager.GetAllModules();
        HostLogger.Information(
            "{Product} {Version} 三阶段启动完成，耗时 {ElapsedMs} ms | 模块={Running}/{Total} | 服务={Services} | plugins 包={Plugins}",
            AppMetadata.ProductName,
            AppMetadata.DisplayVersion,
            sw.ElapsedMilliseconds,
            all.Count(m => m.State == ModuleLifecycleState.Running),
            all.Count,
            Services.GetRegisteredServiceNames().Count,
            PluginHost.Plugins.Count(p => p.State == PluginLoadState.Loaded));
    }

    public string BuildRuntimeSummary()
    {
        var cfg = ConfigService.Current;
        var modules = ModuleManager.GetAllModules();
        var reminders = ReminderService?.GetAll();
        var plugins = PluginHost.Plugins;
        var builtIns = plugins.Where(p => p.Tier == PluginTier.BuiltInModule).ToList();
        var users = plugins.Where(p => p.Tier != PluginTier.BuiltInModule).ToList();

        return string.Join(Environment.NewLine, new[]
        {
            $"版本: {AppMetadata.ProductName} {AppMetadata.DisplayVersion} ({AppMetadata.VersionCode})",
            $"运行目录: {BaseDirectory}",
            $"数据目录: {DataDirectory}",
            $"主题: {cfg.Theme} | 强调色: {cfg.AccentHex}",
            $"已注册模块: {modules.Count} (运行中 {modules.Count(m => m.State == ModuleLifecycleState.Running)} | 停用 {modules.Count(m => m.State == ModuleLifecycleState.Disabled)} | 故障 {modules.Count(m => m.State == ModuleLifecycleState.Faulted)})",
            $"Stage 2 本体模块包: 已加载 {builtIns.Count(p => p.State == PluginLoadState.Loaded)} / {builtIns.Count}",
            $"Stage 3 用户扩展包: 已加载 {users.Count(p => p.State == PluginLoadState.Loaded)} | 禁用 {users.Count(p => p.State == PluginLoadState.Disabled)} | 失败 {users.Count(p => p.State == PluginLoadState.Failed)}",
            $"已注册服务: {string.Join(", ", Services.GetRegisteredServiceNames())}",
            $"待办提醒: {reminders?.Count(r => !r.IsCompleted) ?? 0} / 总数 {reminders?.Count ?? 0}",
            $"今日专注: {FocusService?.GetTodayTotalMinutes() ?? 0} 分钟 ({FocusService?.GetTodaySessionCount() ?? 0} 轮)",
            $"指路索引: {WayfinderService?.Status.TotalIndexedEntries ?? 0} 条 | 索引源 {WayfinderService?.GetRegisteredSources().Count ?? 0} 个",
            $"桌面卡片: 显示中 {DesktopCardService?.GetAll().Count(c => c.IsVisible) ?? 0} / 总数 {DesktopCardService?.GetAll().Count ?? 0}"
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _alertSubscription.Dispose();
        _shutdown.Cancel();
        await _initialIndex.ConfigureAwait(false);
        _shutdown.Dispose();
        HostLogger.Information("正在关闭 {Product} {Version} ...", AppMetadata.ProductName, AppMetadata.DisplayVersion);
        await ModuleManager.ShutdownAllAsync().ConfigureAwait(false);
        await PluginHost.ShutdownAsync().ConfigureAwait(false);
        Diagnostics.FlushAndClose();
    }
}
