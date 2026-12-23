using CompassDesk.Contracts;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;

namespace CompassDesk.Module.Reminders;

public sealed class RemindersModule : IWorkspaceModule
{
    public const string DesktopCardId = "card.reminders";

    private ReminderService? _service;
    private IWayfinderRegistry? _wayfinderRegistry;
    private IDesktopCardRegistry? _desktopCardRegistry;
    private ILocalizationService? _localization;
    private IDisposable? _configSub;
    private IDisposable? _desktopCardContentSub;
    private volatile int _pollIntervalSeconds = 5;

    public ModuleDescriptor Descriptor { get; } = new()
    {
        ModuleId = "module.reminders",
        DisplayName = "日常提醒",
        Version = AppMetadata.DisplayVersion,
        Category = ModuleCategory.Productivity,
        Description = "管理日常待办、重复提醒、延后(Snooze)与后台到期调度；可与专注模式免打扰和指路搜索自动联动。",
        IconGlyph = "\uE823",
        DefaultOrder = 1,
        IsCoreModule = false,
        Dependencies = Array.Empty<string>(),
        OptionalDependencies = new[] { "module.focus", "module.wayfinder", "module.desktopcards" },
        ProvidedCapabilities = new[] { "IReminderService", "IWayfinderSource", "ReminderScheduler" }
    };

    public void ConfigureServices(IServiceRegistry services, IModuleContext context)
    {
        _pollIntervalSeconds = Math.Max(1, context.Config.Current.ReminderCheckIntervalSeconds);
        _configSub = context.EventBus.Subscribe<ConfigChangedEvent>(evt =>
            _pollIntervalSeconds = Math.Max(1, evt.Config.ReminderCheckIntervalSeconds));

        _service = new ReminderService(
            context.DataDirectory,
            context.EventBus,
            context.Logger,
            isFocusDndActive: () =>
                context.Modules.IsModuleRunning("module.focus") &&
                context.Services.TryGetService<IFocusService>(out var focus) &&
                focus is not null &&
                focus.IsDndActive,
            pollIntervalSecondsProvider: () => _pollIntervalSeconds);

        services.RegisterSingleton<IReminderService>(_service);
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
        if (_service is null)
        {
            return;
        }

        if (context.Services.TryGetService<IWayfinderRegistry>(out var registry) && registry is not null)
        {
            _wayfinderRegistry = registry;
            _wayfinderRegistry.RegisterSource(_service);
        }

        _service.StartScheduler();

        if (context.Services.TryGetService<IDesktopCardRegistry>(out var cardRegistry) && cardRegistry is not null)
        {
            _desktopCardRegistry = cardRegistry;
            _desktopCardRegistry.RegisterProvider(new DesktopCardProviderRegistration
            {
                CardId = DesktopCardId,
                OwnerId = Descriptor.ModuleId,
                GetTitle = () => T("desktopcards.default.reminders", "日常提醒"),
                IconGlyph = "\uE823",
                TargetModuleId = Descriptor.ModuleId,
                DefaultWidth = 300,
                DefaultHeight = 280,
                DisplayOrder = 10,
                BuildSnapshot = BuildDesktopCardSnapshot
            });
            _desktopCardContentSub?.Dispose();
            _desktopCardContentSub = context.EventBus.Subscribe<RemindersChangedEvent>(_ =>
                _desktopCardRegistry?.NotifyProviderUpdated(DesktopCardId));
        }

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

        _desktopCardContentSub?.Dispose();
        _desktopCardContentSub = null;
        (_desktopCardRegistry ?? context.Services.GetService<IDesktopCardRegistry>())?.UnregisterProvider(DesktopCardId);

        _service.StopScheduler();
        (_wayfinderRegistry ?? context.Services.GetService<IWayfinderRegistry>())?.UnregisterSource(_service.SourceId);

        if (context.Services.TryGetService<IWayfinderService>(out var wayfinder) && wayfinder is not null)
        {
            await wayfinder.RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
        }
    }

    public Task ShutdownAsync(IModuleContext context, CancellationToken ct = default)
    {
        _desktopCardContentSub?.Dispose();
        _desktopCardContentSub = null;
        _configSub?.Dispose();
        _configSub = null;
        _service?.Dispose();
        return Task.CompletedTask;
    }

    private DesktopCardContentSnapshot BuildDesktopCardSnapshot()
    {
        var service = _service;
        if (service is null)
        {
            return new DesktopCardContentSnapshot
            {
                Summary = T("desktopcards.card.moduleStopped", "关联模块未运行"),
                EmptyText = T("empty.reminders", "暂无提醒"),
                FooterLinkText = T("desktopcards.card.openReminders", "打开提醒 →")
            };
        }

        var pending = service.GetAll().Where(r => !r.IsCompleted).ToList();
        var completeLabel = T("common.complete", "完成");
        var snoozeLabel = T("common.snooze10m", "延后 10m");

        var rows = pending.Take(12).Select(item => new DesktopCardRow
        {
            Title = item.Title,
            Subtitle = (item.SnoozedUntil ?? item.DueAt).ToString("MM-dd HH:mm"),
            Actions = new[]
            {
                new DesktopCardRowAction
                {
                    Label = completeLabel,
                    IsPrimary = true,
                    ExecuteAsync = ct => service.ToggleCompleteAsync(item.Id, ct)
                },
                new DesktopCardRowAction
                {
                    Label = snoozeLabel,
                    IsPrimary = false,
                    ExecuteAsync = ct => service.SnoozeAsync(item.Id, TimeSpan.FromMinutes(10), ct)
                }
            }
        }).ToList();

        return new DesktopCardContentSnapshot
        {
            Summary = F("desktopcards.preview.reminders", "待办提醒 {0} 条", pending.Count),
            EmptyText = T("empty.reminders", "暂无提醒"),
            FooterLinkText = T("desktopcards.card.openReminders", "打开提醒 →"),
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
                Summary = _localization?.Get("health.reminders.uninit") ?? "ReminderService 尚未实例化"
            });
        }

        var all = _service.GetAll();
        var pending = all.Count(r => !r.IsCompleted);
        var status = _service.IsSchedulerRunning ? HealthStatus.Healthy : HealthStatus.Degraded;

        return Task.FromResult(new ModuleHealthReport
        {
            ModuleId = Descriptor.ModuleId,
            Status = status,
            Summary = _service.IsSchedulerRunning
                ? (_localization?.Format("health.reminders.ok", pending, all.Count) ?? $"调度运行中 · 待办 {pending} / 总计 {all.Count}")
                : (_localization?.Get("health.reminders.stopped") ?? "提醒后台调度器未运行"),
            Details = new Dictionary<string, string>
            {
                ["SchedulerRunning"] = _service.IsSchedulerRunning.ToString(),
                ["PendingCount"] = pending.ToString(),
                ["TotalCount"] = all.Count.ToString()
            }
        });
    }
}
