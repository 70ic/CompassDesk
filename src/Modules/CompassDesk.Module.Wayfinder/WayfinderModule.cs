using CompassDesk.Contracts;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;

namespace CompassDesk.Module.Wayfinder;

public sealed class WayfinderModule : IWorkspaceModule
{
    public const string DesktopCardId = "card.wayfinder";

    private WayfinderService? _service;
    private IDesktopCardRegistry? _desktopCardRegistry;
    private ILocalizationService? _localization;
    private IDisposable? _remindersSubscription;
    private IDisposable? _focusSubscription;
    private IDisposable? _desktopCardContentSub;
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
        OptionalDependencies = new[] { "module.desktopcards" },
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
            if (context.Services.TryGetService<IDesktopCardRegistry>(out var cardRegistry) && cardRegistry is not null)
            {
                _desktopCardRegistry = cardRegistry;
                _desktopCardRegistry.RegisterProvider(new DesktopCardProviderRegistration
                {
                    CardId = DesktopCardId,
                    OwnerId = Descriptor.ModuleId,
                    GetTitle = () => T("desktopcards.default.wayfinder", "常用路标"),
                    IconGlyph = "\uE721",
                    TargetModuleId = Descriptor.ModuleId,
                    DefaultWidth = 300,
                    DefaultHeight = 280,
                    DisplayOrder = 20,
                    BuildSnapshot = BuildDesktopCardSnapshot
                });
                _desktopCardContentSub?.Dispose();
                _desktopCardContentSub = context.EventBus.Subscribe<WayfinderIndexUpdatedEvent>(_ =>
                    _desktopCardRegistry?.NotifyProviderUpdated(DesktopCardId));
            }

            await _service.RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
        }
    }

    public Task StopAsync(IModuleContext context, CancellationToken ct = default)
    {
        _desktopCardContentSub?.Dispose();
        _desktopCardContentSub = null;
        (_desktopCardRegistry ?? context.Services.GetService<IDesktopCardRegistry>())?.UnregisterProvider(DesktopCardId);
        _remindersSubscription?.Dispose();
        _remindersSubscription = null;
        _focusSubscription?.Dispose();
        _focusSubscription = null;
        return Task.CompletedTask;
    }

    public Task ShutdownAsync(IModuleContext context, CancellationToken ct = default) => StopAsync(context, ct);

    private DesktopCardContentSnapshot BuildDesktopCardSnapshot()
    {
        var service = _service;
        if (service is null)
        {
            return new DesktopCardContentSnapshot
            {
                Summary = T("desktopcards.card.moduleStopped", "关联模块未运行"),
                EmptyText = T("empty.waypoints", "暂无常用路标"),
                FooterLinkText = T("desktopcards.card.openWayfinder", "打开指路 →")
            };
        }

        var waypoints = service.GetCustomWaypoints();
        var openLabel = T("common.open", "打开");
        var revealLabel = T("common.reveal", "定位");

        var rows = waypoints.Take(16).Select(wp =>
        {
            var entry = new WayfinderEntry
            {
                Title = wp.Title,
                TargetPath = wp.TargetPath,
                Kind = WayfinderEntryKind.Waypoint,
                SourceId = "builtin.waypoints"
            };
            return new DesktopCardRow
            {
                Title = wp.Title,
                Subtitle = wp.TargetPath,
                Actions = new[]
                {
                    new DesktopCardRowAction
                    {
                        Label = openLabel,
                        IsPrimary = true,
                        ExecuteAsync = ct => service.OpenEntryAsync(entry, ct)
                    },
                    new DesktopCardRowAction
                    {
                        Label = revealLabel,
                        IsPrimary = false,
                        ExecuteAsync = _ =>
                        {
                            service.RevealInExplorer(entry);
                            return Task.CompletedTask;
                        }
                    }
                }
            };
        }).ToList();

        return new DesktopCardContentSnapshot
        {
            Summary = F("desktopcards.preview.wayfinder", "常用路标 {0} 个", waypoints.Count),
            EmptyText = T("empty.waypoints", "暂无常用路标"),
            FooterLinkText = T("desktopcards.card.openWayfinder", "打开指路 →"),
            Rows = rows
        };
    }

    private string T(string key, string fallback) =>
        _localization is not null && _localization.TryGet(key, out var val) ? val : fallback;

    private string F(string key, string fallback, params object[] args)
    {
        var tpl = T(key, fallback);
        try { return string.Format(tpl, args); }
        catch (FormatException) { return fallback; }
    }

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
