using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed record KindFilterOption(string Label, WayfinderEntryKind? Kind);

public sealed class WayfinderRowViewModel
{
    public WayfinderEntry Entry { get; }
    public string Title => Entry.Title;
    public string KindLabel { get; }
    public string BreadcrumbGuide => Entry.BreadcrumbGuide;

    public WayfinderRowViewModel(WayfinderEntry entry)
    {
        Entry = entry;
        KindLabel = Loc.Enum("wayfinderKind", entry.Kind);
    }
}

public sealed class WayfinderViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private bool _suppressSelectionEvents;

    private string _searchQuery = string.Empty;
    private WayfinderEntryKind? _filterKind;
    private KindFilterOption? _selectedFilter;
    private string _indexStatusText = Loc.T("wayfinder.status.empty");
    private bool _isIndexing;
    private string _feedbackMessage = string.Empty;

    private string _newWpTitle = string.Empty;
    private string _newWpPath = string.Empty;
    private string _newWpCategory = Loc.T("wayfinder.defaultCategory");
    private string _newWpNote = string.Empty;
    private string _newWpKeywords = string.Empty;

    private string _newRootName = string.Empty;
    private string _newRootPath = string.Empty;
    private int _newRootDepth = 2;

    public IReadOnlyList<WayfinderRowViewModel> Results { get; private set; } = Array.Empty<WayfinderRowViewModel>();
    public BatchObservableCollection<CustomWaypoint> CustomWaypoints { get; } = new();
    public BatchObservableCollection<WayfinderIndexRoot> IndexRoots { get; } = new();
    public ObservableCollection<KindFilterOption> KindFilters { get; } = new();

    public string SearchQuery
    {
        get => _searchQuery;
        set
        {
            if (SetProperty(ref _searchQuery, value))
            {
                ExecuteSearch();
            }
        }
    }

    public KindFilterOption? SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (SetProperty(ref _selectedFilter, value) && value is not null && !_suppressSelectionEvents)
            {
                _filterKind = value.Kind;
                ExecuteSearch();
            }
        }
    }

    public string IndexStatusText { get => _indexStatusText; set => SetProperty(ref _indexStatusText, value); }
    public bool IsIndexing { get => _isIndexing; set => SetProperty(ref _isIndexing, value); }
    public string FeedbackMessage { get => _feedbackMessage; set => SetProperty(ref _feedbackMessage, value); }

    public string NewWpTitle { get => _newWpTitle; set => SetProperty(ref _newWpTitle, value); }
    public string NewWpPath { get => _newWpPath; set => SetProperty(ref _newWpPath, value); }
    public string NewWpCategory { get => _newWpCategory; set => SetProperty(ref _newWpCategory, value); }
    public string NewWpNote { get => _newWpNote; set => SetProperty(ref _newWpNote, value); }
    public string NewWpKeywords { get => _newWpKeywords; set => SetProperty(ref _newWpKeywords, value); }

    public string NewRootName { get => _newRootName; set => SetProperty(ref _newRootName, value); }
    public string NewRootPath { get => _newRootPath; set => SetProperty(ref _newRootPath, value); }
    public int NewRootDepth { get => _newRootDepth; set => SetProperty(ref _newRootDepth, value); }

    public AsyncRelayCommand RebuildIndexCommand { get; }
    public AsyncRelayCommand OpenEntryCommand { get; }
    public RelayCommand RevealEntryCommand { get; }
    public RelayCommand CopyPathCommand { get; }
    public AsyncRelayCommand AddWaypointCommand { get; }
    public AsyncRelayCommand DeleteWaypointCommand { get; }
    public AsyncRelayCommand AddIndexRootCommand { get; }
    public AsyncRelayCommand RemoveIndexRootCommand { get; }

    public WayfinderViewModel(WorkspaceHost host)
    {
        _host = host;

        RebuildIndexCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.WayfinderService is null) return;
            FeedbackMessage = Loc.T("wayfinder.msg.rebuilding");
            await _host.WayfinderService.RebuildIndexAsync();
            var status = _host.WayfinderService.Status;
            FeedbackMessage = status.LastError ?? Loc.F("wayfinder.msg.rebuilt", status.TotalIndexedEntries);
        });

        OpenEntryCommand = new AsyncRelayCommand(async param =>
        {
            if (param is WayfinderEntry entry && _host.WayfinderService is not null)
            {
                var ok = await _host.WayfinderService.OpenEntryAsync(entry);
                FeedbackMessage = ok
                    ? Loc.F("wayfinder.msg.opened", entry.Title)
                    : Loc.F("wayfinder.msg.openFailed", entry.TargetPath);
            }
        });

        RevealEntryCommand = new RelayCommand(param =>
        {
            if (param is WayfinderEntry entry && _host.WayfinderService is not null)
            {
                var ok = _host.WayfinderService.RevealInExplorer(entry);
                FeedbackMessage = ok
                    ? Loc.F("wayfinder.msg.revealed", entry.Title)
                    : Loc.T("wayfinder.msg.revealUnsupported");
            }
        });

        CopyPathCommand = new RelayCommand(param =>
        {
            if (param is WayfinderEntry entry && !string.IsNullOrWhiteSpace(entry.TargetPath))
            {
                Exception? lastEx = null;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        Clipboard.SetText(entry.TargetPath);
                        FeedbackMessage = Loc.F("wayfinder.msg.copied", entry.TargetPath);
                        return;
                    }
                    catch (ExternalException ex)
                    {
                        lastEx = ex;
                        Thread.Sleep(20);
                    }
                }
                _host.HostLogger.Warning(lastEx, "复制路径到剪贴板失败: {Path}", entry.TargetPath);
                FeedbackMessage = Loc.F("wayfinder.msg.openFailed", entry.TargetPath);
            }
        });

        AddWaypointCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.WayfinderService is null) return;
            if (string.IsNullOrWhiteSpace(NewWpTitle) || string.IsNullOrWhiteSpace(NewWpPath))
            {
                FeedbackMessage = Loc.T("wayfinder.msg.wpRequired");
                return;
            }

            var kws = NewWpKeywords.Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            await _host.WayfinderService.AddCustomWaypointAsync(NewWpTitle, NewWpPath, NewWpCategory, NewWpNote, kws);
            FeedbackMessage = Loc.F("wayfinder.msg.wpAdded", NewWpTitle);
            NewWpTitle = string.Empty;
            NewWpPath = string.Empty;
            NewWpNote = string.Empty;
            NewWpKeywords = string.Empty;
            RefreshSideLists();
        });

        DeleteWaypointCommand = new AsyncRelayCommand(async param =>
        {
            if (param is CustomWaypoint wp && _host.WayfinderService is not null)
            {
                await _host.WayfinderService.DeleteCustomWaypointAsync(wp.Id);
                FeedbackMessage = Loc.F("wayfinder.msg.wpDeleted", wp.Title);
                RefreshSideLists();
            }
        });

        AddIndexRootCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.WayfinderService is null) return;
            if (string.IsNullOrWhiteSpace(NewRootPath))
            {
                FeedbackMessage = Loc.T("wayfinder.msg.rootRequired");
                return;
            }
            await _host.WayfinderService.AddIndexRootAsync(NewRootName, NewRootPath, NewRootDepth);
            FeedbackMessage = Loc.F("wayfinder.msg.rootAdded", NewRootPath);
            NewRootName = string.Empty;
            NewRootPath = string.Empty;
            RefreshSideLists();
        });

        RemoveIndexRootCommand = new AsyncRelayCommand(async param =>
        {
            if (param is WayfinderIndexRoot root && _host.WayfinderService is not null)
            {
                await _host.WayfinderService.RemoveIndexRootAsync(root.Id);
                FeedbackMessage = Loc.F("wayfinder.msg.rootRemoved", root.DisplayName);
                RefreshSideLists();
            }
        });

        RebuildFilters();
    }

    public void Activate()
    {
        RefreshSideLists();
        if (_host.WayfinderService is { } service) UpdateIndexStatus(service.Status);
        ExecuteSearch();
    }

    public void RefreshLanguage()
    {
        RebuildFilters();
        if (_host.WayfinderService is not null)
        {
            UpdateIndexStatus(_host.WayfinderService.Status);
        }
        else
        {
            IndexStatusText = Loc.T("wayfinder.status.empty");
        }
        ExecuteSearch();
    }

    private void RebuildFilters()
    {
        _suppressSelectionEvents = true;
        try
        {
            KindFilters.Clear();
            KindFilters.Add(new KindFilterOption(Loc.T("common.all"), null));
            KindFilters.Add(new KindFilterOption(Loc.Enum("wayfinderKind", WayfinderEntryKind.Waypoint), WayfinderEntryKind.Waypoint));
            KindFilters.Add(new KindFilterOption(Loc.Enum("wayfinderKind", WayfinderEntryKind.PluginRoute), WayfinderEntryKind.PluginRoute));
            KindFilters.Add(new KindFilterOption(Loc.Enum("wayfinderKind", WayfinderEntryKind.File), WayfinderEntryKind.File));
            KindFilters.Add(new KindFilterOption(Loc.Enum("wayfinderKind", WayfinderEntryKind.Folder), WayfinderEntryKind.Folder));
            KindFilters.Add(new KindFilterOption(Loc.Enum("wayfinderKind", WayfinderEntryKind.Application), WayfinderEntryKind.Application));
            KindFilters.Add(new KindFilterOption(Loc.Enum("wayfinderKind", WayfinderEntryKind.Reminder), WayfinderEntryKind.Reminder));
            KindFilters.Add(new KindFilterOption(Loc.Enum("wayfinderKind", WayfinderEntryKind.Command), WayfinderEntryKind.Command));
            _selectedFilter = KindFilters.FirstOrDefault(f => f.Kind == _filterKind) ?? KindFilters[0];
            OnPropertyChanged(nameof(SelectedFilter));
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    public void ApplyExternalQuery(string query)
    {
        _searchQuery = query;
        OnPropertyChanged(nameof(SearchQuery));
    }

    public void UpdateIndexStatus(WayfinderIndexStatus status)
    {
        IsIndexing = status.IsIndexing;
        IndexStatusText = status.IsIndexing
            ? Loc.T("wayfinder.status.scanning")
            : Loc.F("wayfinder.status.summary", status.TotalIndexedEntries, status.LastDurationMs) +
              (status.LastIndexedAt.HasValue ? Loc.F("wayfinder.status.updatedAt", status.LastIndexedAt.Value.ToString("HH:mm:ss")) : string.Empty);
    }

    public void RefreshSideLists()
    {
        if (_host.WayfinderService is null)
        {
            CustomWaypoints.ReplaceAll(Array.Empty<CustomWaypoint>());
            IndexRoots.ReplaceAll(Array.Empty<WayfinderIndexRoot>());
            return;
        }

        CustomWaypoints.ReplaceAll(_host.WayfinderService.GetCustomWaypoints());
        IndexRoots.ReplaceAll(_host.WayfinderService.GetIndexRoots());
    }

    public void ExecuteSearch()
    {
        var limit = string.IsNullOrWhiteSpace(SearchQuery) ? 20 : 50;
        var matches = _host.WayfinderService?.Search(SearchQuery, _filterKind, limit);
        Results = matches?.Select(m => new WayfinderRowViewModel(m)).ToArray()
                  ?? Array.Empty<WayfinderRowViewModel>();
        OnPropertyChanged(nameof(Results));
    }
}
