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

    private string _focusSummary = "未开始";
    private string _focusSubtext = "";
    private int _pendingReminderCount;
    private int _todayFocusMinutes;
    private int _indexedCount;
    private int _loadedPluginCount;
    private string _runtimeStatusSummary = string.Empty;
    private string _versionStatusLabel = $"{AppMetadata.ProductName} {AppMetadata.DisplayVersion}";
    private string _modulesStatusLabel = "模块 0/0";
    private string _remindersStatusLabel = "待办 0";
    private string _wayfinderStatusLabel = "索引 0";
    private string _pluginsStatusLabel = "插件 0";
    private string _logStatusLabel = "日志 Information";

    public ObservableCollection<ReminderItem> UpcomingReminders { get; } = new();
    public ObservableCollection<CustomWaypoint> PinnedWaypoints { get; } = new();
    public ObservableCollection<ZoneContribution> PluginHighlights { get; } = new();

    public string FocusSummary { get => _focusSummary; set => SetProperty(ref _focusSummary, value); }
    public string FocusSubtext { get => _focusSubtext; set => SetProperty(ref _focusSubtext, value); }
    public int PendingReminderCount { get => _pendingReminderCount; set => SetProperty(ref _pendingReminderCount, value); }
    public int TodayFocusMinutes { get => _todayFocusMinutes; set => SetProperty(ref _todayFocusMinutes, value); }
    public int IndexedCount { get => _indexedCount; set => SetProperty(ref _indexedCount, value); }
    public int LoadedPluginCount { get => _loadedPluginCount; set => SetProperty(ref _loadedPluginCount, value); }
    public string RuntimeStatusSummary { get => _runtimeStatusSummary; set => SetProperty(ref _runtimeStatusSummary, value); }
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

        Refresh();
    }

    public void Refresh()
    {
        UpcomingReminders.Clear();
        if (_host.ModuleManager.IsModuleRunning("module.reminders") && _host.ReminderService is not null)
        {
            var pending = _host.ReminderService.GetAll().Where(r => !r.IsCompleted).ToList();
            PendingReminderCount = pending.Count;
            foreach (var item in pending.Take(5))
            {
                UpcomingReminders.Add(item);
            }
        }
        else
        {
            PendingReminderCount = 0;
        }

        PinnedWaypoints.Clear();
        if (_host.ModuleManager.IsModuleRunning("module.wayfinder") && _host.WayfinderService is not null)
        {
            foreach (var wp in _host.WayfinderService.GetCustomWaypoints().Where(w => w.PinnedToOverview).Take(5))
            {
                PinnedWaypoints.Add(wp);
            }
            IndexedCount = _host.WayfinderService.Status.TotalIndexedEntries;
        }
        else
        {
            IndexedCount = 0;
        }

        PluginHighlights.Clear();
        foreach (var c in _host.ZoneContributions.GetContributions().Take(4))
        {
            PluginHighlights.Add(c);
        }
        LoadedPluginCount = _host.PluginHost.Plugins.Count(p => p.State == PluginLoadState.Loaded);

        if (_host.ModuleManager.IsModuleRunning("module.focus") && _host.FocusService is not null)
        {
            var snap = _host.FocusService.CurrentSnapshot;
            FocusSummary = snap.Phase switch
            {
                FocusPhase.Focusing => Loc.F("overview.focus.focusing", $"{snap.Remaining:mm\\:ss}"),
                FocusPhase.Paused => Loc.F("overview.focus.paused", $"{snap.Remaining:mm\\:ss}"),
                FocusPhase.ShortBreak => Loc.F("overview.focus.shortBreak", $"{snap.Remaining:mm\\:ss}"),
                FocusPhase.LongBreak => Loc.F("overview.focus.longBreak", $"{snap.Remaining:mm\\:ss}"),
                _ => Loc.T("overview.focus.ready")
            };
            var presetLabel = Loc.PresetName(snap.ActivePreset);
            FocusSubtext = snap.Phase == FocusPhase.Idle
                ? presetLabel
                : $"{presetLabel} · {Loc.T(snap.SuppressReminderPopups ? "overview.focus.dndOn" : "overview.focus.dndOff")}";
            TodayFocusMinutes = _host.FocusService.GetTodayTotalMinutes();
        }
        else
        {
            FocusSummary = Loc.T("overview.focus.disabled");
            FocusSubtext = "module.focus";
            TodayFocusMinutes = 0;
        }

        var modules = _host.ModuleManager.GetAllModules();
        var running = modules.Count(m => m.State == ModuleLifecycleState.Running);
        var logLevel = _host.Diagnostics.GetMinimumLevel();
        VersionStatusLabel = $"{AppMetadata.ProductName} {AppMetadata.DisplayVersion}";
        ModulesStatusLabel = Loc.F("overview.status.modules", running, modules.Count);
        RemindersStatusLabel = Loc.F("overview.status.reminders", PendingReminderCount);
        WayfinderStatusLabel = Loc.F("overview.status.wayfinder", IndexedCount);
        PluginsStatusLabel = Loc.F("overview.status.plugins", LoadedPluginCount);
        LogStatusLabel = Loc.F("overview.status.log", logLevel);
        RuntimeStatusSummary = $"{VersionStatusLabel}  ·  {ModulesStatusLabel}  ·  {RemindersStatusLabel}  ·  {WayfinderStatusLabel}  ·  {PluginsStatusLabel}  ·  {LogStatusLabel}";
    }
}
