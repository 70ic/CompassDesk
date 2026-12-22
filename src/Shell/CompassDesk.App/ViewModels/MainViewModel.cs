using System.Collections.ObjectModel;
using System.Windows.Threading;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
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

    private NavZoneItem? _selectedNavZone;
    private object? _currentZoneViewModel;
    private string _quickSearchText = string.Empty;
    private string _focusPillText = Loc.T("main.focusPill.idle");
    private bool _isFocusModuleRunning;
    private bool _isWayfinderModuleRunning;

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
    public PluginsZoneViewModel PluginsVm { get; }
    public ModulesViewModel ModulesVm { get; }
    public DiagnosticsViewModel DiagnosticsVm { get; }
    public SettingsViewModel SettingsVm { get; }

    public NavZoneItem? SelectedNavZone { get => _selectedNavZone; set => SetProperty(ref _selectedNavZone, value); }
    public object? CurrentZoneViewModel { get => _currentZoneViewModel; set => SetProperty(ref _currentZoneViewModel, value); }
    public string QuickSearchText { get => _quickSearchText; set => SetProperty(ref _quickSearchText, value); }
    public string FocusPillText { get => _focusPillText; set => SetProperty(ref _focusPillText, value); }
    public bool IsFocusModuleRunning { get => _isFocusModuleRunning; set => SetProperty(ref _isFocusModuleRunning, value); }
    public bool IsWayfinderModuleRunning { get => _isWayfinderModuleRunning; set => SetProperty(ref _isWayfinderModuleRunning, value); }

    public ReminderItem? ActiveAlertReminder { get => _activeAlertReminder; set => SetProperty(ref _activeAlertReminder, value); }
    public bool HasAlertBanner { get => _hasAlertBanner; set => SetProperty(ref _hasAlertBanner, value); }
    public int SuppressedAlertCount { get => _suppressedAlertCount; set => SetProperty(ref _suppressedAlertCount, value); }

    public RelayCommand SelectZoneCommand { get; }
    public RelayCommand QuickSearchSubmitCommand { get; }
    public RelayCommand JumpToFocusCommand { get; }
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
            if (ActiveAlertReminder is not null && _host.ReminderService is not null)
            {
                await _host.ReminderService.SnoozeAsync(ActiveAlertReminder.Id, TimeSpan.FromMinutes(10));
            }
            HasAlertBanner = false;
            ActiveAlertReminder = null;
        });

        AlertCompleteCommand = new AsyncRelayCommand(async () =>
        {
            if (ActiveAlertReminder is not null && _host.ReminderService is not null)
            {
                await _host.ReminderService.ToggleCompleteAsync(ActiveAlertReminder.Id);
            }
            HasAlertBanner = false;
            ActiveAlertReminder = null;
        });

        AlertDismissCommand = new RelayCommand(() =>
        {
            HasAlertBanner = false;
            ActiveAlertReminder = null;
        });

        WireEvents();
        SyncModuleCapabilities();
        RebuildNavigation();
        NavigateToModule(host.ConfigService.Current.DefaultModuleId);
        UpdateStatusBar();
        if (host.FocusService is not null)
        {
            UpdateFocusPill(host.FocusService.CurrentSnapshot);
        }
    }

    private void RegisterModuleViews()
    {
        _viewRegistry.Register("module.overview", () => OverviewVm, _ => OverviewVm.Refresh());
        _viewRegistry.Register("module.reminders", () => RemindersVm, _ => RemindersVm.Refresh());
        _viewRegistry.Register("module.focus", () => FocusVm, _ => FocusVm.LoadLists());
        _viewRegistry.Register("module.wayfinder", () => WayfinderVm, _ => { WayfinderVm.RefreshSideLists(); WayfinderVm.ExecuteSearch(); });
        _viewRegistry.Register("module.plugins", () => PluginsVm, _ => PluginsVm.Refresh());
        _viewRegistry.Register("module.modules", () => ModulesVm, _ => ModulesVm.Refresh());
        _viewRegistry.Register("module.diagnostics", () => DiagnosticsVm, _ => DiagnosticsVm.RefreshLogs());
        _viewRegistry.Register("module.settings", () => SettingsVm, _ => { SettingsVm.RefreshZones(); SettingsVm.RefreshPlugins(); });
    }

    private void WireEvents()
    {
        _subscriptions.Add(_host.EventBus.Subscribe<RemindersChangedEvent>(_ => OnUi(() =>
        {
            RemindersVm.Refresh();
            FocusVm.RefreshReminders();
            OverviewVm.Refresh();
            UpdateStatusBar();
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<ReminderTriggeredEvent>(evt => OnUi(() =>
        {
            if (evt.SuppressedByFocus)
            {
                SuppressedAlertCount++;
            }
            else
            {
                ActiveAlertReminder = evt.Reminder;
                HasAlertBanner = true;
            }
            UpdateStatusBar();
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<FocusStateChangedEvent>(evt => OnUi(() =>
        {
            FocusVm.ApplySnapshot(evt.Snapshot);
            UpdateFocusPill(evt.Snapshot);
            OverviewVm.Refresh();
            if (evt.Snapshot.Phase is FocusPhase.Idle or FocusPhase.ShortBreak or FocusPhase.LongBreak)
            {
                SuppressedAlertCount = 0;
            }
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<FocusSessionCompletedEvent>(_ => OnUi(() =>
        {
            FocusVm.RefreshHistory();
            OverviewVm.Refresh();
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<WayfinderIndexUpdatedEvent>(evt => OnUi(() =>
        {
            WayfinderVm.UpdateIndexStatus(evt.Status);
            WayfinderVm.ExecuteSearch();
            OverviewVm.Refresh();
            UpdateStatusBar();
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<PluginsReloadedEvent>(_ => OnUi(() =>
        {
            PluginsVm.Refresh();
            SettingsVm.RefreshPlugins();
            OverviewVm.Refresh();
            UpdateStatusBar();
        })));

        _subscriptions.Add(_host.EventBus.Subscribe<ModuleStateChangedEvent>(evt => OnUi(() =>
        {
            SyncModuleCapabilities();
            RebuildNavigation();
            ModulesVm.Refresh();
            SettingsVm.RefreshZones();
            SettingsVm.RefreshPlugins();
            PluginsVm.Refresh();
            OverviewVm.Refresh();
            UpdateStatusBar();

            if (evt.CurrentState != ModuleLifecycleState.Running &&
                SelectedNavZone is not null &&
                string.Equals(SelectedNavZone.ZoneId, evt.ModuleId, StringComparison.OrdinalIgnoreCase))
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

        _subscriptions.Add(_host.EventBus.Subscribe<ConfigChangedEvent>(_ => OnUi(UpdateStatusBar)));

        _subscriptions.Add(_host.EventBus.Subscribe<LanguageChangedEvent>(_ => OnUi(OnLanguageChanged)));

        _host.Diagnostics.LogReceived += OnLogReceivedFromSerilog;
    }

    private void OnLanguageChanged()
    {
        RebuildNavigation();
        OverviewVm.Refresh();
        RemindersVm.RefreshLanguage();
        FocusVm.RefreshLanguage();
        WayfinderVm.RefreshLanguage();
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
    }

    private void OnLogReceivedFromSerilog(LogEntry entry)
    {
        OnUi(() => DiagnosticsVm.OnLogReceived(entry));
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
        FocusPillText = snap.Phase switch
        {
            FocusPhase.Focusing => Loc.F("main.focusPill.focusing", $"{snap.Remaining:mm\\:ss}"),
            FocusPhase.Paused => Loc.F("main.focusPill.paused", $"{snap.Remaining:mm\\:ss}"),
            FocusPhase.ShortBreak => Loc.F("main.focusPill.shortBreak", $"{snap.Remaining:mm\\:ss}"),
            FocusPhase.LongBreak => Loc.F("main.focusPill.longBreak", $"{snap.Remaining:mm\\:ss}"),
            _ => Loc.T("main.focusPill.idle")
        };
    }

    private void UpdateStatusBar()
    {
        OverviewVm.Refresh();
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

    public void Dispose()
    {
        _host.Diagnostics.LogReceived -= OnLogReceivedFromSerilog;
        foreach (var sub in _subscriptions)
        {
            sub.Dispose();
        }
        _subscriptions.Clear();
    }
}
