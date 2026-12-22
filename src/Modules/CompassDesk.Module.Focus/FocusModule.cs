using CompassDesk.Contracts;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;

namespace CompassDesk.Module.Focus;

public sealed class FocusModule : IWorkspaceModule
{
    private FocusService? _service;
    private IWayfinderRegistry? _wayfinderRegistry;
    private ILocalizationService? _localization;

    public ModuleDescriptor Descriptor { get; } = new()
    {
        ModuleId = "module.focus",
        DisplayName = "专注模式",
        Version = AppMetadata.DisplayVersion,
        Category = ModuleCategory.Productivity,
        Description = "番茄钟与自定义专注计时器、休息轮换、专注期免打扰状态发布与今日统计。",
        IconGlyph = "\uE916",
        DefaultOrder = 2,
        IsCoreModule = false,
        Dependencies = Array.Empty<string>(),
        OptionalDependencies = new[] { "module.wayfinder", "module.reminders" },
        ProvidedCapabilities = new[] { "IFocusService", "IWayfinderSource", "FocusTimer" }
    };

    public void ConfigureServices(IServiceRegistry services, IModuleContext context)
    {
        _service = new FocusService(context.DataDirectory, context.Config, context.EventBus, context.Logger);
        services.RegisterSingleton<IFocusService>(_service);
    }

    public async Task InitializeAsync(IModuleContext context, CancellationToken ct = default)
    {
        _localization = context.Services.GetService<ILocalizationService>();
        if (_service is not null)
        {
            await _service.InitializeAsync(ct).ConfigureAwait(false);
            _service.SelectPreset(context.Config.Current.ActiveFocusPresetId);
        }
    }

    public async Task StartAsync(IModuleContext context, CancellationToken ct = default)
    {
        if (_service is null)
        {
            return;
        }

        if (context.Services.TryGetService<IWayfinderRegistry>(out var registry) && registry is not null)
        {
            _wayfinderRegistry = registry;
            _wayfinderRegistry.RegisterSource(_service);
        }

        _service.StartTicker();

        if (context.Services.TryGetService<IWayfinderService>(out var wayfinder) && wayfinder is not null)
        {
            await wayfinder.RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(IModuleContext context, CancellationToken ct = default)
    {
        if (_service is null)
        {
            return;
        }

        _service.StopTicker();
        if (_service.CurrentSnapshot.Phase != FocusPhase.Idle)
        {
            _service.Reset();
        }
        (_wayfinderRegistry ?? context.Services.GetService<IWayfinderRegistry>())?.UnregisterSource(_service.SourceId);

        if (context.Services.TryGetService<IWayfinderService>(out var wayfinder) && wayfinder is not null)
        {
            await wayfinder.RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
        }
    }

    public Task ShutdownAsync(IModuleContext context, CancellationToken ct = default)
    {
        _service?.Dispose();
        return Task.CompletedTask;
    }

    public Task<ModuleHealthReport> CheckHealthAsync(CancellationToken ct = default)
    {
        if (_service is null)
        {
            return Task.FromResult(new ModuleHealthReport
            {
                ModuleId = Descriptor.ModuleId,
                Status = HealthStatus.Unhealthy,
                Summary = _localization?.Get("health.focus.uninit") ?? "FocusService 尚未实例化"
            });
        }

        var status = _service.IsTickerRunning ? HealthStatus.Healthy : HealthStatus.Degraded;
        var snap = _service.CurrentSnapshot;

        var phaseLabel = _localization is not null && _localization.TryGet($"enum.focusPhase.{snap.Phase}", out var p)
            ? p
            : snap.Phase.ToString();

        return Task.FromResult(new ModuleHealthReport
        {
            ModuleId = Descriptor.ModuleId,
            Status = status,
            Summary = _service.IsTickerRunning
                ? (_localization?.Format("health.focus.ok", phaseLabel, _service.GetTodayTotalMinutes()) ?? $"阶段={snap.Phase} · 今日专注 {_service.GetTodayTotalMinutes()} 分钟")
                : (_localization?.Get("health.focus.stopped") ?? "专注计时器线程未运行"),
            Details = new Dictionary<string, string>
            {
                ["TickerRunning"] = _service.IsTickerRunning.ToString(),
                ["Phase"] = snap.Phase.ToString(),
                ["TodayMinutes"] = _service.GetTodayTotalMinutes().ToString()
            }
        });
    }
}
