using System.Collections.ObjectModel;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Mvvm;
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

    private string _focusSummary = "未开始专注";
    private string _focusSubtext = "点击进入专注模式开始 25 分钟番茄钟";
    private int _pendingReminderCount;
    private int _todayFocusMinutes;
    private int _indexedCount;
    private int _loadedPluginCount;

    public ObservableCollection<ReminderItem> UpcomingReminders { get; } = new();
    public ObservableCollection<CustomWaypoint> PinnedWaypoints { get; } = new();
    public ObservableCollection<ZoneContribution> PluginHighlights { get; } = new();

    public string FocusSummary { get => _focusSummary; set => SetProperty(ref _focusSummary, value); }
    public string FocusSubtext { get => _focusSubtext; set => SetProperty(ref _focusSubtext, value); }
    public int PendingReminderCount { get => _pendingReminderCount; set => SetProperty(ref _pendingReminderCount, value); }
    public int TodayFocusMinutes { get => _todayFocusMinutes; set => SetProperty(ref _todayFocusMinutes, value); }
    public int IndexedCount { get => _indexedCount; set => SetProperty(ref _indexedCount, value); }
    public int LoadedPluginCount { get => _loadedPluginCount; set => SetProperty(ref _loadedPluginCount, value); }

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
                    _host.FocusService.Start("总览快速启动");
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
            foreach (var wp in _host.WayfinderService.GetCustomWaypoints().Where(w => w.PinnedToOverview).Take(6))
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
        LoadedPluginCount = _host.PluginHost?.Plugins.Count(p => p.State == PluginLoadState.Loaded) ?? 0;

        if (_host.ModuleManager.IsModuleRunning("module.focus") && _host.FocusService is not null)
        {
            var snap = _host.FocusService.CurrentSnapshot;
            FocusSummary = snap.Phase switch
            {
                FocusPhase.Focusing => $"专注中 · {snap.Remaining:mm\\:ss}",
                FocusPhase.Paused => $"已暂停 · {snap.Remaining:mm\\:ss}",
                FocusPhase.ShortBreak => $"短休息 · {snap.Remaining:mm\\:ss}",
                FocusPhase.LongBreak => $"长休息 · {snap.Remaining:mm\\:ss}",
                _ => "准备就绪"
            };
            FocusSubtext = snap.Phase == FocusPhase.Idle
                ? $"当前预设：{snap.ActivePreset.Name} ({snap.ActivePreset.FocusMinutes} 分钟)"
                : $"预设：{snap.ActivePreset.Name} · {(snap.SuppressReminderPopups ? "免打扰开启" : "允许提醒")}";
            TodayFocusMinutes = _host.FocusService.GetTodayTotalMinutes();
        }
        else
        {
            FocusSummary = "模块已停用";
            FocusSubtext = "可在「模块中心」随时热启用专注模式";
            TodayFocusMinutes = 0;
        }
    }
}
