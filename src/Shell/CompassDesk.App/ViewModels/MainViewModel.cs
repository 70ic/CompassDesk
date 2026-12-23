using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows.Threading;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.App.Services;
using CompassDesk.App.Shell;
using CompassDesk.Contracts;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly WorkspaceHost _host;
    private readonly Dispatcher _dispatcher;
    private readonly ModuleViewRegistry _viewRegistry = new();
    private readonly List<IDisposable> _subscriptions = new();
    private readonly SystemMonitorService _systemMonitor;

    private NavZoneItem? _selectedNavZone;
    private object? _currentZoneViewModel;
    private string _quickSearchText = string.Empty;
    private string _focusPillText = Loc.T("main.focusPill.idle");
    private string _cpuMonitorText = "CPU 0%";
    private string _memoryMonitorText = Loc.F("sysmon.mem", 0);
    private string _gpuMonitorText = Loc.T("sysmon.gpuUnavailable");
    private bool _windowMinimized;
    private bool _isCleaningMemory;
    private DateTimeOffset _memoryFeedbackUntil = DateTimeOffset.MinValue;
    private bool _isFocusModuleRunning;
    private bool _isWayfinderModuleRunning;

    private readonly Queue<ReminderItem> _alerts = new();
    private readonly ConcurrentQueue<LogEntry> _pendingUiLogs = new();
    private int _logFlushScheduled;
    private volatile bool _isDiagnosticsActive;
    private ReminderItem? _activeAlertReminder;
    private bool _hasAlertBanner;
    private int _suppressedAlertCount;

    public string ProductTitle => $"{AppMetadata.ProductName} {AppMetadata.DisplayVersion}";
    public string VersionShort => AppMetadata.DisplayVersion;
    public string AppSubtitle => AppMetadata.AppSubtitle;

    public ObservableCollection<NavZoneItem> NavigationZones { get; } = new();

    public OverviewViewModel OverviewVm { get; }
    public RemindersViewModel RemindersVm { get; }
    public FocusViewModel FocusVm { get; }
    public WayfinderViewModel WayfinderVm { get; }
    public DesktopCardsViewModel DesktopCardsVm { get; }
    public PluginsZoneViewModel PluginsVm { get; }
    public ModulesViewModel ModulesVm { get; }
    public DiagnosticsViewModel DiagnosticsVm { get; }
    public SettingsViewModel SettingsVm { get; }

    public NavZoneItem? SelectedNavZone { get => _selectedNavZone; set => SetProperty(ref _selectedNavZone, value); }
    public object? CurrentZoneViewModel
    {
        get => _currentZoneViewModel;
        set
        {
            if (SetProperty(ref _currentZoneViewModel, value))
            {
                var isDiag = ReferenceEquals(value, DiagnosticsVm);
                _isDiagnosticsActive = isDiag;
                if (!isDiag)
                {
                    while (_pendingUiLogs.TryDequeue(out _)) { }
                }
                UpdateMonitorState();
            }
        }
    }
    public string QuickSearchText { get => _quickSearchText; set => SetProperty(ref _quickSearchText, value); }
    public string FocusPillText { get => _focusPillText; set => SetProperty(ref _focusPillText, value); }
    public string CpuMonitorText { get => _cpuMonitorText; set => SetProperty(ref _cpuMonitorText, value); }
    public string MemoryMonitorText { get => _memoryMonitorText; set => SetProperty(ref _memoryMonitorText, value); }
    public string GpuMonitorText { get => _gpuMonitorText; set => SetProperty(ref _gpuMonitorText, value); }
    public bool IsFocusModuleRunning { get => _isFocusModuleRunning; set => SetProperty(ref _isFocusModuleRunning, value); }
    public bool IsWayfinderModuleRunning { get => _isWayfinderModuleRunning; set => SetProperty(ref _isWayfinderModuleRunning, value); }

    public ReminderItem? ActiveAlertReminder { get => _activeAlertReminder; set => SetProperty(ref _activeAlertReminder, value); }
    public bool HasAlertBanner { get => _hasAlertBanner; set => SetProperty(ref _hasAlertBanner, value); }
    public int SuppressedAlertCount { get => _suppressedAlertCount; set => SetProperty(ref _suppressedAlertCount, value); }

    public RelayCommand SelectZoneCommand { get; }
    public RelayCommand QuickSearchSubmitCommand { get; }
    public RelayCommand JumpToFocusCommand { get; }
    public AsyncRelayCommand CleanMemoryCommand { get; }
    public AsyncRelayCommand AlertSnoozeCommand { get; }
    public AsyncRelayCommand AlertCompleteCommand { get; }
    public RelayCommand AlertDismissCommand { get; }

    public MainViewModel(WorkspaceHost host, Dispatcher dispatcher)
    {
        _host = host;
        _dispatcher = dispatcher;

        OverviewVm = new OverviewViewModel(host, NavigateToModule, entry =>
        {
            if (host.WayfinderService is not null)
            {
                _ = host.WayfinderService.OpenEntryAsync(entry);
            }
        });
        RemindersVm = new RemindersViewModel(host);
        FocusVm = new FocusViewModel(host);
        WayfinderVm = new WayfinderViewModel(host);
        DesktopCardsVm = new DesktopCardsViewModel(host, NavigateToModule);
        PluginsVm = new PluginsZoneViewModel(host);
        ModulesVm = new ModulesViewModel(host);
        DiagnosticsVm = new DiagnosticsViewModel(host);
        SettingsVm = new SettingsViewModel(host, RebuildNavigation);

        RegisterModuleViews();

        SelectZoneCommand = new RelayCommand(param =>
        {
            if (param is string moduleId)
            {
                NavigateToModule(moduleId);
            }
            else if (param is NavZoneItem item)
            {
                NavigateToModule(item.ZoneId);
            }
        });

        QuickSearchSubmitCommand = new RelayCommand(() =>
        {
            if (!_host.ModuleManager.IsModuleRunning("module.wayfinder"))
            {
                NavigateToModule("module.modules");
                return;
            }
            WayfinderVm.ApplyExternalQuery(QuickSearchText);
            NavigateToModule("module.wayfinder");
        });

        JumpToFocusCommand = new RelayCommand(() =>
        {
            NavigateToModule(_host.ModuleManager.IsModuleRunning("module.focus") ? "module.focus" : "module.modules");
        });

        AlertSnoozeCommand = new AsyncRelayCommand(async () =>
        {
            if (ActiveAlertReminder is { } alert && _host.ReminderService is { } service)
            {
                await service.SnoozeAsync(alert.Id, TimeSpan.FromMinutes(10));
                if (ActiveAlertReminder == alert) DismissAlert();
            }
        });

        AlertCompleteCommand = new AsyncRelayCommand(async () =>
        {
            if (ActiveAlertReminder is { } alert && _host.ReminderService is { } service)
            {
                await service.ToggleCompleteAsync(alert.Id);
                if (ActiveAlertReminder == alert) DismissAlert();
            }
        });

        AlertDismissCommand = new RelayCommand(DismissAlert);

        _systemMonitor = new SystemMonitorService(_host.Diagnostics.CreateZoneLogger("SystemMonitor"));
        _systemMonitor.MetricsUpdated += OnSystemMetricsUpdated;
        ApplySystemMetrics(_systemMonitor.Latest);

        CleanMemoryCommand = new AsyncRelayCommand(async () =>
        {
            await TrimMemorySafelyFromTrayAsync();
        });

        WireEvents();
        SyncModuleCapabilities();
        RebuildNavigation();
        NavigateToModule(host.ConfigService.Current.DefaultModuleId);
        if (host.FocusService is not null)
        {
            UpdateFocusPill(host.FocusService.CurrentSnapshot);
        }
    }

    private void RegisterModuleViews()
    {
        _viewRegistry.Register("module.overview", () => OverviewVm, _ => OverviewVm.Refresh());
        _viewRegistry.Register("module.reminders", () => RemindersVm, _ => RemindersVm.Refresh());
        _viewRegistry.Register("module.focus", () => FocusVm, _ => FocusVm.Activate());
        _viewRegistry.Register("module.wayfinder", () => WayfinderVm, _ => WayfinderVm.Activate());
        _viewRegistry.Register("module.desktopcards", () => DesktopCardsVm, _ => DesktopCardsVm.Refresh());
        _viewRegistry.Register("module.plugins", () => PluginsVm, _ => PluginsVm.Refresh());
        _viewRegistry.Register("module.modules", () => ModulesVm, _ => ModulesVm.Refresh());
        _viewRegistry.Register("module.diagnostics", () => DiagnosticsVm, _ => DiagnosticsVm.RefreshLogs());
        _viewRegistry.Register("module.settings", () => SettingsVm, _ => { SettingsVm.RefreshZones(); SettingsVm.RefreshPlugins(); });
    }

    public async Task<MemoryCleanupResult?> TrimMemorySafelyFromTrayAsync()
    {
        if (_isCleaningMemory)
        {
            return null;
        }

        _isCleaningMemory = true;
        MemoryMonitorText = Loc.T("sysmon.memCleaning");
        try
        {
            var result = await _systemMonitor.TrimMemorySafelyAsync();
            _memoryFeedbackUntil = DateTimeOffset.UtcNow.AddSeconds(3);
            MemoryMonitorText = result.FreedMb >= 1.0
                ? Loc.F("sysmon.memFreed", result.Snapshot.MemoryPercent, (int)Math.Round(result.FreedMb))
                : Loc.F("sysmon.memTrimmed", result.Snapshot.MemoryPercent);
            CpuMonitorText = Loc.F("sysmon.cpu", (int)Math.Round(result.Snapshot.CpuPercent));
            GpuMonitorText = result.Snapshot.GpuPercent.HasValue
                ? Loc.F("sysmon.gpu", (int)Math.Round(result.Snapshot.GpuPercent.Value))
                : Loc.T("sysmon.gpuUnavailable");
            return result;
        }
        catch (Exception ex)
        {
            _host.HostLogger.Warning(ex, "安全清理内存失败。");
            _memoryFeedbackUntil = DateTimeOffset.MinValue;
            ApplySystemMetrics(_systemMonitor.Latest);
            return null;
        }
        finally
        {
            _isCleaningMemory = false;
        }
    }

    private void DismissAlert()
    {
        _alerts.TryDequeue(out _);
        UpdateAlertBanner();
    }

    private void OnAlertQueued() => OnUi(() =>
    {
        while (_host.PendingAlerts.TryDequeue(out var evt))
        {
            if (evt.SuppressedByFocus) SuppressedAlertCount++;
            else _alerts.Enqueue(evt.Reminder);
        }
        UpdateAlertBanner();
    });

    private void UpdateAlertBanner()
    {
        ActiveAlertReminder = _alerts.TryPeek(out var next) ? next : null;
        HasAlertBanner = ActiveAlertReminder is not null;
    }

    private void RemoveObsoleteAlerts()
    {
        if (_alerts.Count == 0 || _host.ReminderService is not { } reminders) return;
        var due = reminders.GetAll()
            .Where(r => !r.IsCompleted && (r.SnoozedUntil ?? r.DueAt) <= r.LastTriggeredAt)
            .Select(r => (r.Id, r.LastTriggeredAt)).ToHashSet();
        for (int i = _alerts.Count; i > 0; i--)
        {
            var alert = _alerts.Dequeue();
            if (due.Contains((alert.Id, alert.LastTriggeredAt))) _alerts.Enqueue(alert);
        }
        UpdateAlertBanner();
    }

    private void WireEvents()
    {
        _subscriptions.Add(_host.EventBus.Subscribe<RemindersChangedEvent>(_ => OnUi(() =>
        {
            RemoveObsoleteAlerts();
            if (CurrentZoneViewModel == RemindersVm) RemindersVm.Refresh();
            if (CurrentZoneViewModel == FocusVm) FocusVm.RefreshReminders();
            if (CurrentZoneViewModel == OverviewVm) OverviewVm.RefreshReminders();
            if (CurrentZoneViewModel == DesktopCardsVm) DesktopCardsVm.Refresh();
        })));

        _host.AlertQueued += OnAlertQueued;
        OnAlertQueued();

        _subscriptions.Add(_host.EventBus.Subscribe<FocusStateChangedEvent>(evt => OnUi(() =>
        {
            if (!_windowMinimized)
            {
                FocusVm.ApplySnapshot(evt.Snapshot);
                UpdateFocusPill(evt.Snapshot);
                if (CurrentZoneViewModel == OverviewVm) OverviewVm.ApplyFocusSnapshot(evt.Snapshot);
            }
            if (evt.Snapshot.Phase is FocusPhase.Idle or FocusPhase.ShortBreak or FocusPhase.LongBreak)
            {
                SuppressedAlertCount = 0;
            }
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<FocusSessionCompletedEvent>(_ => OnUi(() =>
        {
            if (CurrentZoneViewModel == FocusVm) FocusVm.RefreshHistory();
            if (CurrentZoneViewModel == OverviewVm)
                OverviewVm.TodayFocusMinutes = _host.FocusService?.GetTodayTotalMinutes() ?? 0;
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<WayfinderIndexUpdatedEvent>(evt => OnUi(() =>
        {
            WayfinderVm.UpdateIndexStatus(evt.Status);
            if (!evt.Status.IsIndexing)
            {
                if (CurrentZoneViewModel == WayfinderVm) WayfinderVm.ExecuteSearch();
                if (CurrentZoneViewModel == OverviewVm) OverviewVm.RefreshWayfinder();
                if (CurrentZoneViewModel == DesktopCardsVm) DesktopCardsVm.Refresh();
            }
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<DesktopCardsChangedEvent>(_ => OnUi(() =>
        {
            if (CurrentZoneViewModel == DesktopCardsVm) DesktopCardsVm.Refresh();
        })));
        _subscriptions.Add(_host.EventBus.Subscribe<DesktopCardProviderContentChangedEvent>(_ => OnUi(() =>
        {
            if (CurrentZoneViewModel == DesktopCardsVm) DesktopCardsVm.Refresh();
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<PluginsReloadedEvent>(_ => OnUi(() =>
        {
            if (CurrentZoneViewModel == PluginsVm) PluginsVm.Refresh();
            if (CurrentZoneViewModel == SettingsVm) SettingsVm.RefreshPlugins();
            if (CurrentZoneViewModel == OverviewVm) OverviewVm.RefreshPlugins();
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<ModuleStateChangedEvent>(evt => OnUi(() =>
        {
            if (evt.ModuleId == "module.reminders" && evt.CurrentState == ModuleLifecycleState.Disabled)
            {
                _alerts.Clear();
                UpdateAlertBanner();
            }
            var wasSelected = string.Equals(SelectedNavZone?.ZoneId, evt.ModuleId, StringComparison.OrdinalIgnoreCase);
            SyncModuleCapabilities();
            RebuildNavigation();
            if (CurrentZoneViewModel == ModulesVm) ModulesVm.Refresh();
            if (CurrentZoneViewModel == SettingsVm)
            {
                SettingsVm.RefreshZones();
                SettingsVm.RefreshPlugins();
            }
            if (CurrentZoneViewModel == PluginsVm) PluginsVm.Refresh();
            if (CurrentZoneViewModel == OverviewVm) OverviewVm.Refresh();
            if (CurrentZoneViewModel == FocusVm && evt.ModuleId == "module.reminders") FocusVm.RefreshReminders();

            if (evt.CurrentState != ModuleLifecycleState.Running && wasSelected)
            {
                NavigateToModule("module.overview");
            }
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<ModulesOrderChangedEvent>(_ => OnUi(() =>
        {
            RebuildNavigation();
            ModulesVm.Refresh();
            SettingsVm.RefreshZones();
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<ConfigChangedEvent>(_ => OnUi(OverviewVm.RefreshLogLevel)));

        _subscriptions.Add(_host.EventBus.Subscribe<LanguageChangedEvent>(_ => OnUi(OnLanguageChanged)));

        _host.Diagnostics.LogReceived += OnLogReceivedFromSerilog;
    }

    private void OnLanguageChanged()
    {
        RebuildNavigation();
        OverviewVm.Refresh();
        RemindersVm.RefreshLanguage();
        if (CurrentZoneViewModel == FocusVm) FocusVm.Activate();
        if (IsWayfinderModuleRunning && _host.WayfinderService is { } wayfinder)
            _ = wayfinder.RefreshSnapshotFromSourcesAsync();
        WayfinderVm.RefreshLanguage();
        DesktopCardsVm.RefreshLanguage();
        PluginsVm.Refresh();
        ModulesVm.RefreshLanguage();
        DiagnosticsVm.RefreshLanguage();
        SettingsVm.RefreshLanguage();

        if (CurrentZoneViewModel is DynamicModuleViewModel dynamicVm)
        {
            dynamicVm.Refresh();
        }

        if (_host.FocusService is not null)
        {
            UpdateFocusPill(_host.FocusService.CurrentSnapshot);
        }
        else
        {
            FocusPillText = Loc.T("main.focusPill.idle");
        }

        if (!_isCleaningMemory && DateTimeOffset.UtcNow >= _memoryFeedbackUntil)
        {
            ApplySystemMetrics(_systemMonitor.Latest);
        }
    }

    private void OnSystemMetricsUpdated(SystemMetricsSnapshot snapshot)
    {
        OnUi(() => ApplySystemMetrics(snapshot));
    }

    private void ApplySystemMetrics(SystemMetricsSnapshot snapshot)
    {
        CpuMonitorText = Loc.F("sysmon.cpu", (int)Math.Round(snapshot.CpuPercent));
        if (!_isCleaningMemory && DateTimeOffset.UtcNow >= _memoryFeedbackUntil)
        {
            MemoryMonitorText = Loc.F("sysmon.mem", snapshot.MemoryPercent);
        }
        GpuMonitorText = snapshot.GpuPercent.HasValue
            ? Loc.F("sysmon.gpu", (int)Math.Round(snapshot.GpuPercent.Value))
            : Loc.T("sysmon.gpuUnavailable");
    }

    private void OnLogReceivedFromSerilog(LogEntry entry)
    {
        if (!_isDiagnosticsActive) return;

        _pendingUiLogs.Enqueue(entry);
        while (_pendingUiLogs.Count > 1000 && _pendingUiLogs.TryDequeue(out _)) { }

        ScheduleLogFlush();
    }

    private void ScheduleLogFlush()
    {
        if (Interlocked.CompareExchange(ref _logFlushScheduled, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Delay(80).ContinueWith(_ => OnUi(FlushPendingLogs), TaskScheduler.Default);
    }

    private void FlushPendingLogs()
    {
        try
        {
            if (!_isDiagnosticsActive)
            {
                while (_pendingUiLogs.TryDequeue(out _)) { }
                return;
            }

            List<LogEntry>? batch = null;
            while (_pendingUiLogs.TryDequeue(out var entry))
            {
                (batch ??= new List<LogEntry>()).Add(entry);
            }

            if (batch is { Count: > 0 })
            {
                DiagnosticsVm.OnLogsReceivedBatch(batch);
            }
        }
        finally
        {
            Volatile.Write(ref _logFlushScheduled, 0);
            if (_isDiagnosticsActive && !_pendingUiLogs.IsEmpty)
            {
                ScheduleLogFlush();
            }
        }
    }

    private void SyncModuleCapabilities()
    {
        IsFocusModuleRunning = _host.ModuleManager.IsModuleRunning("module.focus");
        IsWayfinderModuleRunning = _host.ModuleManager.IsModuleRunning("module.wayfinder");
    }

    private void RebuildNavigation()
    {
        var currentId = SelectedNavZone?.ZoneId;
        NavigationZones.Clear();
        foreach (var m in _host.ModuleManager.GetRunningModules())
        {
            NavigationZones.Add(new NavZoneItem
            {
                ZoneId = m.Descriptor.ModuleId,
                DisplayName = Loc.ModuleName(m.Descriptor.ModuleId, m.Descriptor.DisplayName),
                IconGlyph = m.Descriptor.IconGlyph,
                Description = Loc.ModuleDesc(m.Descriptor.ModuleId, m.Descriptor.Description),
                IsSelected = string.Equals(m.Descriptor.ModuleId, currentId, StringComparison.OrdinalIgnoreCase)
            });
        }

        SelectedNavZone = NavigationZones.FirstOrDefault(n => n.IsSelected) ?? NavigationZones.FirstOrDefault();
    }

    public void NavigateToModule(string moduleId)
    {
        var target = NavigationZones.FirstOrDefault(n => string.Equals(n.ZoneId, moduleId, StringComparison.OrdinalIgnoreCase))
                     ?? NavigationZones.FirstOrDefault();
        if (target is null)
        {
            return;
        }

        foreach (var item in NavigationZones)
        {
            item.IsSelected = item.ZoneId == target.ZoneId;
        }
        SelectedNavZone = target;

        CurrentZoneViewModel = _viewRegistry.ResolveAndActivate(target.ZoneId)
                               ?? new DynamicModuleViewModel(_host, target.ZoneId);
    }

    private void UpdateFocusPill(FocusSnapshot snap)
    {
        var remaining = FocusViewModel.FormatRemaining(snap.Remaining);
        FocusPillText = snap.Phase switch
        {
            FocusPhase.Focusing => Loc.F("main.focusPill.focusing", remaining),
            FocusPhase.Paused => Loc.F("main.focusPill.paused", remaining),
            FocusPhase.ShortBreak => Loc.F("main.focusPill.shortBreak", remaining),
            FocusPhase.LongBreak => Loc.F("main.focusPill.longBreak", remaining),
            _ => Loc.T("main.focusPill.idle")
        };
    }

    private void OnUi(Action action)
    {
        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (_dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            _dispatcher.InvokeAsync(action);
        }
    }

    public void SetWindowMinimized(bool minimized)
    {
        var wasMinimized = _windowMinimized;
        _windowMinimized = minimized;
        UpdateMonitorState();
        if (wasMinimized && !minimized && _host.FocusService is { } focus)
        {
            var snap = focus.CurrentSnapshot;
            FocusVm.ApplySnapshot(snap);
            UpdateFocusPill(snap);
            if (CurrentZoneViewModel == OverviewVm) OverviewVm.ApplyFocusSnapshot(snap);
        }
    }

    private void UpdateMonitorState() => _systemMonitor.SetPaused(_windowMinimized || CurrentZoneViewModel != OverviewVm);

    public void Dispose()
    {
        _host.AlertQueued -= OnAlertQueued;
        _systemMonitor.MetricsUpdated -= OnSystemMetricsUpdated;
        _systemMonitor.Dispose();
        _host.Diagnostics.LogReceived -= OnLogReceivedFromSerilog;
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
    }
}
