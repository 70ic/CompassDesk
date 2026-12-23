using CompassDesk.Contracts;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;

namespace CompassDesk.Module.Wayfinder;

public sealed class WayfinderModule : IWorkspaceModule
{
    private WayfinderService? _service;
    private ILocalizationService? _localization;
    private IDisposable? _remindersSubscription;
    private IDisposable? _focusSubscription;
    private int _lastPhase;

    public ModuleDescriptor Descriptor { get; } = new()
    {
        ModuleId = "module.wayfinder",
        DisplayName = "索引与指路",
        Version = AppMetadata.DisplayVersion,
        Category = ModuleCategory.Navigation,
        Description = "统一索引本机常用目录、开始菜单应用、自定义路标与跨模块/插件指路源，提供路径面包屑定位。",
        IconGlyph = "\uE721",
        DefaultOrder = 3,
        IsCoreModule = false,
        Dependencies = Array.Empty<string>(),
        OptionalDependencies = Array.Empty<string>(),
        ProvidedCapabilities = new[] { "IWayfinderService", "IWayfinderRegistry", "LocalFileIndexer", "StartMenuIndexer" }
    };

    public void ConfigureServices(IServiceRegistry services, IModuleContext context)
    {
        _service = new WayfinderService(
            context.DataDirectory,
            context.LogDirectory,
            context.Config,
            context.EventBus,
            context.Logger);

        services.RegisterSingleton<IWayfinderService>(_service);
        services.RegisterSingleton<IWayfinderRegistry>(_service);
    }

    public async Task InitializeAsync(IModuleContext context, CancellationToken ct = default)
    {
        _localization = context.Services.GetService<ILocalizationService>();
        if (_service is not null)
        {
            await _service.InitializeAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task StartAsync(IModuleContext context, CancellationToken ct = default)
    {
        if (_service is not null)
        {
            // 指路模块可能在其他模块之后才首次启用。
            if (context.Modules.IsModuleRunning("module.reminders") &&
                context.Services.GetService<IReminderService>() is IWayfinderSource reminders)
                _service.RegisterSource(reminders);
            if (context.Modules.IsModuleRunning("module.focus") &&
                context.Services.GetService<IFocusService>() is IWayfinderSource focus)
                _service.RegisterSource(focus);

            _remindersSubscription?.Dispose();
            _remindersSubscription = context.EventBus.Subscribe<RemindersChangedEvent>(_ =>
            {
                _service.RequestSourceRefresh("module.reminders");
            });
            Volatile.Write(ref _lastPhase, (int)(context.Services.GetService<IFocusService>()?.CurrentSnapshot.Phase ?? FocusPhase.Idle));
            _focusSubscription?.Dispose();
            _focusSubscription = context.EventBus.Subscribe<FocusStateChangedEvent>(evt =>
            {
                var nextPhase = (int)evt.Snapshot.Phase;
                if (Interlocked.Exchange(ref _lastPhase, nextPhase) == nextPhase) return;
                _service.RequestSourceRefresh("module.focus");
            });
            await _service.RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
        }
    }

    public Task StopAsync(IModuleContext context, CancellationToken ct = default)
    {
        _remindersSubscription?.Dispose();
        _remindersSubscription = null;
        _focusSubscription?.Dispose();
        _focusSubscription = null;
        return Task.CompletedTask;
    }

    public Task ShutdownAsync(IModuleContext context, CancellationToken ct = default) => StopAsync(context, ct);

    public Task<ModuleHealthReport> CheckHealthAsync(CancellationToken ct = default)
    {
        if (_service is null)
        {
            return Task.FromResult(new ModuleHealthReport
            {
                ModuleId = Descriptor.ModuleId,
                Status = HealthStatus.Unhealthy,
                Summary = _localization?.Get("health.wayfinder.uninit") ?? "WayfinderService 尚未实例化"
            });
        }

        var st = _service.Status;
        var sourceCount = _service.GetRegisteredSources().Count;
        var health = string.IsNullOrWhiteSpace(st.LastError) ? HealthStatus.Healthy : HealthStatus.Degraded;

        return Task.FromResult(new ModuleHealthReport
        {
            ModuleId = Descriptor.ModuleId,
            Status = health,
            Summary = health == HealthStatus.Healthy
                ? (_localization?.Format("health.wayfinder.ok", st.TotalIndexedEntries, sourceCount) ?? $"索引 {st.TotalIndexedEntries} 条 · 已挂载 {sourceCount} 个索引源")
                : (_localization?.Format("health.wayfinder.error", st.LastError ?? string.Empty) ?? $"上次索引异常: {st.LastError}"),
            Details = new Dictionary<string, string>
            {
                ["TotalEntries"] = st.TotalIndexedEntries.ToString(),
                ["SourceCount"] = sourceCount.ToString(),
                ["LastDurationMs"] = st.LastDurationMs.ToString()
            }
        });
    }
}
