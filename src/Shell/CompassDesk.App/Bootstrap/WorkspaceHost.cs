using System.Diagnostics;
using System.IO;
using CompassDesk.Contracts;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;
using CompassDesk.Core.Config;
using CompassDesk.Core.Events;
using CompassDesk.Core.Modularity;
using CompassDesk.Core.Plugins;
using CompassDesk.Diagnostics;
using Serilog;

namespace CompassDesk.App.Bootstrap;

public sealed class ShellCoreModule : IWorkspaceModule
{
    private readonly Func<Task<ModuleHealthReport>>? _customHealthCheck;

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
    public Task InitializeAsync(IModuleContext context, CancellationToken ct = default) => Task.CompletedTask;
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
            Summary = "核心宿主模块运行正常"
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
    public string BaseDirectory { get; }
    public string DataDirectory { get; }
    public string LogDirectory { get; }
    public string PluginDirectory { get; }

    public DiagnosticsService Diagnostics { get; }
    public ServiceRegistry Services { get; }
    public InProcessEventBus EventBus { get; }
    public WorkspaceConfigService ConfigService { get; }
    public ZoneContributionRegistry ZoneContributions { get; }
    public ModuleManager ModuleManager { get; }
    public PluginHostService PluginHost { get; }
    public ILogger HostLogger { get; }

    public IReminderService? ReminderService => Services.GetService<IReminderService>();
    public IFocusService? FocusService => Services.GetService<IFocusService>();
    public IWayfinderService? WayfinderService => Services.GetService<IWayfinderService>();

    public WorkspaceHost(string? baseDirectory = null, string? dataDirectoryOverride = null)
    {
        BaseDirectory = Path.GetFullPath(baseDirectory ?? AppContext.BaseDirectory);
        DataDirectory = string.IsNullOrWhiteSpace(dataDirectoryOverride)
            ? Path.Combine(BaseDirectory, "data")
            : Path.GetFullPath(dataDirectoryOverride);
        LogDirectory = Path.Combine(DataDirectory, "logs");
        PluginDirectory = Path.Combine(BaseDirectory, "plugins");

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(PluginDirectory);

        Diagnostics = new DiagnosticsService(LogDirectory, "Information", setAsGlobalLogger: true);
        HostLogger = Diagnostics.CreateZoneLogger("Host");
        Services = new ServiceRegistry(Diagnostics.CreateZoneLogger("Kernel"));
        EventBus = new InProcessEventBus(Diagnostics.CreateZoneLogger("EventBus"));
        ConfigService = new WorkspaceConfigService(DataDirectory, EventBus, Diagnostics.CreateZoneLogger("Config"));
        ZoneContributions = new ZoneContributionRegistry(Diagnostics.CreateZoneLogger("Plugins"));

        ModuleManager = new ModuleManager(
            DataDirectory,
            LogDirectory,
            Services,
            ConfigService,
            EventBus,
            Diagnostics);

        PluginHost = new PluginHostService(
            PluginDirectory,
            ConfigService,
            Diagnostics,
            EventBus,
            Services,
            ModuleManager,
            ZoneContributions);

        // 注册本体核心基础设施服务
        Services.RegisterSingleton<IDiagnosticsService>(Diagnostics);
        Services.RegisterSingleton<IEventBus>(EventBus);
        Services.RegisterSingleton<IWorkspaceConfigService>(ConfigService);
        Services.RegisterSingleton<IZoneContributionRegistry>(ZoneContributions);
        Services.RegisterSingleton<IModuleManager>(ModuleManager);
        Services.RegisterSingleton<IPluginHostService>(PluginHost);

        RegisterCoreHostModules();
    }

    private void RegisterCoreHostModules()
    {
        ModuleManager.RegisterModule(new ShellCoreModule(
            "module.overview", "工作台总览", "聚合展示运行中模块的关键指标、近期提醒、专注状态与常用路标。", "🏠", 0,
            new[] { "Dashboard" }));

        ModuleManager.RegisterModule(new ShellCoreModule(
            "module.plugins", "插件扩展", "查看与管理从 plugins/ 动态加载的本体模块、用户模块与插件扩展卡片。", "🧩", 4,
            new[] { "PluginBrowser", "TutorialLauncher" },
            customHealthCheck: () =>
            {
                var loaded = PluginHost.Plugins.Count(p => p.State == PluginLoadState.Loaded);
                var failed = PluginHost.Plugins.Count(p => p.State == PluginLoadState.Failed);
                var disabled = PluginHost.Plugins.Count(p => p.State == PluginLoadState.Disabled);
                return Task.FromResult(new ModuleHealthReport
                {
                    ModuleId = "module.plugins",
                    Status = failed > 0 ? HealthStatus.Degraded : HealthStatus.Healthy,
                    Summary = $"已加载 {loaded} · 禁用 {disabled} · 失败 {failed}"
                });
            }));

        ModuleManager.RegisterModule(new ShellCoreModule(
            "module.modules", "模块中心", "查看模块依赖拓扑、生命周期状态、启动耗时、健康自检，并支持运行期热启停与排序。", "🧱", 5,
            new[] { "ModuleInspector", "HealthMonitor" }));

        ModuleManager.RegisterModule(new ShellCoreModule(
            "module.diagnostics", "日志排查", "基于 Serilog 的实时日志流、动态级别切换与诊断报告导出。", "🩺", 6,
            new[] { "SerilogViewer", "DiagnosticsExport" }));

        ModuleManager.RegisterModule(new ShellCoreModule(
            "module.settings", "自定义与设置", "外观主题、强调色、提醒轮询周期与插件总控。", "⚙️", 7,
            new[] { "ThemeSettings", "PluginSettings" }));
    }

    public async Task StartAsync(bool runInitialIndexRebuild = true, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        HostLogger.Information("===================================================");
        HostLogger.Information("[Stage 1/3] 正在启动 {Product} {Version} 本体核心 ...", AppMetadata.ProductName, AppMetadata.DisplayVersion);

        await ConfigService.LoadAsync(ct).ConfigureAwait(false);
        Diagnostics.SetMinimumLevel(ConfigService.Current.MinimumLogLevel);

        // Stage 1: 启动本体核心模块
        await ModuleManager.BootPendingModulesAsync(ct).ConfigureAwait(false);

        // Stage 2: 从 plugins/ 动态加载并启动官方本体模块 (BuiltInModule)
        await PluginHost.LoadBuiltInModulesAsync(ct).ConfigureAwait(false);
        await ModuleManager.BootPendingModulesAsync(ct).ConfigureAwait(false);

        // Stage 3: 从 plugins/ 动态加载用户自定义模块 (UserModule) 与插件 (UserPlugin)
        await PluginHost.LoadUserExtensionsAsync(ct).ConfigureAwait(false);

        await ModuleManager.CheckAllHealthAsync(ct).ConfigureAwait(false);

        if (runInitialIndexRebuild && ModuleManager.IsModuleRunning("module.wayfinder") && WayfinderService is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await WayfinderService.RebuildIndexAsync(CancellationToken.None).ConfigureAwait(false);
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
        var builtIns = PluginHost.Plugins.Where(p => p.Tier == PluginTier.BuiltInModule).ToList();
        var users = PluginHost.Plugins.Where(p => p.Tier != PluginTier.BuiltInModule).ToList();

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
            $"待办提醒: {ReminderService?.GetAll().Count(r => !r.IsCompleted) ?? 0} / 总数 {ReminderService?.GetAll().Count ?? 0}",
            $"今日专注: {FocusService?.GetTodayTotalMinutes() ?? 0} 分钟 ({FocusService?.GetTodaySessionCount() ?? 0} 轮)",
            $"指路索引: {WayfinderService?.Status.TotalIndexedEntries ?? 0} 条 | 索引源 {WayfinderService?.GetRegisteredSources().Count ?? 0} 个"
        });
    }

    public async ValueTask DisposeAsync()
    {
        HostLogger.Information("正在关闭 {Product} {Version} ...", AppMetadata.ProductName, AppMetadata.DisplayVersion);
        await ModuleManager.ShutdownAllAsync().ConfigureAwait(false);
        await PluginHost.ShutdownAsync().ConfigureAwait(false);
        Diagnostics.FlushAndClose();
    }
}
