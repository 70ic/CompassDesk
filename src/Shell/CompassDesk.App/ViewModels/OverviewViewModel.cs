using System.Collections.ObjectModel;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class NavZoneItem : ObservableObject
{
    private bool _isSelected;

    public string ZoneId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string IconGlyph { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class OverviewViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private readonly Action<string> _navigateToModule;
    private readonly Action<WayfinderEntry> _openWayfinderEntry;

    private DateTime _focusStatsDate;
    private string _focusSummary = "未开始";
    private string _focusSubtext = "";
    private int _pendingReminderCount;
    private int _todayFocusMinutes;
    private int _indexedCount;
    private int _loadedPluginCount;
    private string _versionStatusLabel = $"{AppMetadata.ProductName} {AppMetadata.DisplayVersion}";
    private string _modulesStatusLabel = "模块 0/0";
    private string _remindersStatusLabel = "待办 0";
    private string _wayfinderStatusLabel = "索引 0";
    private string _pluginsStatusLabel = "插件 0";
    private string _logStatusLabel = "日志 Information";

    public BatchObservableCollection<ReminderItem> UpcomingReminders { get; } = new();
    public BatchObservableCollection<CustomWaypoint> PinnedWaypoints { get; } = new();
    public BatchObservableCollection<ZoneContribution> PluginHighlights { get; } = new();

    public string FocusSummary { get => _focusSummary; set => SetProperty(ref _focusSummary, value); }
    public string FocusSubtext { get => _focusSubtext; set => SetProperty(ref _focusSubtext, value); }
    public int PendingReminderCount { get => _pendingReminderCount; set => SetProperty(ref _pendingReminderCount, value); }
    public int TodayFocusMinutes { get => _todayFocusMinutes; set => SetProperty(ref _todayFocusMinutes, value); }
    public int IndexedCount { get => _indexedCount; set => SetProperty(ref _indexedCount, value); }
    public int LoadedPluginCount { get => _loadedPluginCount; set => SetProperty(ref _loadedPluginCount, value); }
    public string RuntimeStatusSummary => $"{VersionStatusLabel}  ·  {ModulesStatusLabel}  ·  {RemindersStatusLabel}  ·  {WayfinderStatusLabel}  ·  {PluginsStatusLabel}  ·  {LogStatusLabel}";
    public string VersionStatusLabel { get => _versionStatusLabel; set => SetProperty(ref _versionStatusLabel, value); }
    public string ModulesStatusLabel { get => _modulesStatusLabel; set => SetProperty(ref _modulesStatusLabel, value); }
    public string RemindersStatusLabel { get => _remindersStatusLabel; set => SetProperty(ref _remindersStatusLabel, value); }
    public string WayfinderStatusLabel { get => _wayfinderStatusLabel; set => SetProperty(ref _wayfinderStatusLabel, value); }
    public string PluginsStatusLabel { get => _pluginsStatusLabel; set => SetProperty(ref _pluginsStatusLabel, value); }
    public string LogStatusLabel { get => _logStatusLabel; set => SetProperty(ref _logStatusLabel, value); }

    public RelayCommand QuickStartFocusCommand { get; }
    public RelayCommand NavigateZoneCommand { get; }
    public AsyncRelayCommand OpenWaypointCommand { get; }
    public RelayCommand RevealWaypointCommand { get; }

    public OverviewViewModel(
        WorkspaceHost host,
        Action<string> navigateToModule,
        Action<WayfinderEntry> openWayfinderEntry)
    {
        _host = host;
        _navigateToModule = navigateToModule;
        _openWayfinderEntry = openWayfinderEntry;

        QuickStartFocusCommand = new RelayCommand(() =>
        {
            if (_host.ModuleManager.IsModuleRunning("module.focus") && _host.FocusService is not null)
            {
                if (_host.FocusService.CurrentSnapshot.Phase == FocusPhase.Idle)
                {
                    _host.FocusService.Start(Loc.T("overview.focus.quickTask"));
                }
                _navigateToModule("module.focus");
            }
            else
            {
                _navigateToModule("module.modules");
            }
        });

        NavigateZoneCommand = new RelayCommand(param =>
        {
            if (param is string moduleId)
            {
                _navigateToModule(moduleId);
            }
        });

        OpenWaypointCommand = new AsyncRelayCommand(async param =>
        {
            if (_host.WayfinderService is null) return;
            if (param is CustomWaypoint wp)
            {
                await _host.WayfinderService.OpenEntryAsync(new WayfinderEntry
                {
                    Title = wp.Title,
                    TargetPath = wp.TargetPath,
                    Kind = WayfinderEntryKind.Waypoint,
                    SourceId = "builtin.waypoints"
                });
            }
            else if (param is WayfinderEntry entry)
            {
                _openWayfinderEntry(entry);
            }
        });

        RevealWaypointCommand = new RelayCommand(param =>
        {
            if (_host.WayfinderService is null) return;
            if (param is CustomWaypoint wp)
            {
                _host.WayfinderService.RevealInExplorer(new WayfinderEntry
                {
                    Title = wp.Title,
                    TargetPath = wp.TargetPath,
                    Kind = WayfinderEntryKind.Waypoint
                });
            }
        });
    }

    public void Refresh()
    {
        RefreshReminders();
        RefreshWayfinder();
        RefreshPlugins();

        if (_host.ModuleManager.IsModuleRunning("module.focus") && _host.FocusService is { } focus)
        {
            ApplyFocusSnapshot(focus.CurrentSnapshot);
            TodayFocusMinutes = focus.GetTodayTotalMinutes();
        }
        else
        {
            FocusSummary = Loc.T("overview.focus.disabled");
            FocusSubtext = "module.focus";
            TodayFocusMinutes = 0;
        }

        var modules = _host.ModuleManager.GetAllModules();
        var running = modules.Count(m => m.State == ModuleLifecycleState.Running);
        ModulesStatusLabel = Loc.F("overview.status.modules", running, modules.Count);
        RefreshLogLevel();
    }

    public void RefreshReminders()
    {
        if (_host.ModuleManager.IsModuleRunning("module.reminders") && _host.ReminderService is not null)
        {
            var preview = new List<ReminderItem>(5);
            int pending = 0;
            foreach (var item in _host.ReminderService.GetAll())
            {
                if (item.IsCompleted) continue;
                if (++pending <= 5) preview.Add(item);
            }
            UpcomingReminders.ReplaceAll(preview);
            PendingReminderCount = pending;
        }
        else
        {
            UpcomingReminders.ReplaceAll(Array.Empty<ReminderItem>());
            PendingReminderCount = 0;
        }

        RemindersStatusLabel = Loc.F("overview.status.reminders", PendingReminderCount);
        OnPropertyChanged(nameof(RuntimeStatusSummary));
    }

    public void RefreshWayfinder()
    {
        if (_host.ModuleManager.IsModuleRunning("module.wayfinder") && _host.WayfinderService is not null)
        {
            PinnedWaypoints.ReplaceAll(_host.WayfinderService.GetCustomWaypoints().Where(w => w.PinnedToOverview).Take(5));
            IndexedCount = _host.WayfinderService.Status.TotalIndexedEntries;
        }
        else
        {
            PinnedWaypoints.ReplaceAll(Array.Empty<CustomWaypoint>());
            IndexedCount = 0;
        }

        WayfinderStatusLabel = Loc.F("overview.status.wayfinder", IndexedCount);
        OnPropertyChanged(nameof(RuntimeStatusSummary));
    }

    public void RefreshPlugins()
    {
        PluginHighlights.ReplaceAll(_host.ZoneContributions.GetContributions().Take(4));
        LoadedPluginCount = _host.PluginHost.Plugins.Count(p => p.State == PluginLoadState.Loaded);

        PluginsStatusLabel = Loc.F("overview.status.plugins", LoadedPluginCount);
        OnPropertyChanged(nameof(RuntimeStatusSummary));
    }

    public void ApplyFocusSnapshot(FocusSnapshot snap)
    {
        if (_focusStatsDate != DateTime.Today)
        {
            _focusStatsDate = DateTime.Today;
            TodayFocusMinutes = _host.FocusService?.GetTodayTotalMinutes() ?? 0;
        }
        var remaining = FocusViewModel.FormatRemaining(snap.Remaining);
        FocusSummary = snap.Phase switch
        {
            FocusPhase.Focusing => Loc.F("overview.focus.focusing", remaining),
            FocusPhase.Paused => Loc.F("overview.focus.paused", remaining),
            FocusPhase.ShortBreak => Loc.F("overview.focus.shortBreak", remaining),
            FocusPhase.LongBreak => Loc.F("overview.focus.longBreak", remaining),
            _ => Loc.T("overview.focus.ready")
        };
        var presetLabel = Loc.PresetName(snap.ActivePreset);
        FocusSubtext = snap.Phase == FocusPhase.Idle
            ? presetLabel
            : $"{presetLabel} · {Loc.T(snap.SuppressReminderPopups ? "overview.focus.dndOn" : "overview.focus.dndOff")}";
    }

    public void RefreshLogLevel()
    {
        LogStatusLabel = Loc.F("overview.status.log", _host.Diagnostics.GetMinimumLevel());
        OnPropertyChanged(nameof(RuntimeStatusSummary));
    }
}
