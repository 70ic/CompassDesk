using System.Collections.ObjectModel;
using System.Windows;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed record KindFilterOption(string Label, WayfinderEntryKind? Kind);

public sealed class WayfinderViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;

    private string _searchQuery = string.Empty;
    private KindFilterOption _selectedFilter;
    private string _indexStatusText = "索引尚未构建";
    private bool _isIndexing;
    private string _feedbackMessage = string.Empty;

    private string _newWpTitle = string.Empty;
    private string _newWpPath = string.Empty;
    private string _newWpCategory = "常用路标";
    private string _newWpNote = string.Empty;
    private string _newWpKeywords = string.Empty;

    private string _newRootName = string.Empty;
    private string _newRootPath = string.Empty;
    private int _newRootDepth = 2;

    public ObservableCollection<WayfinderEntry> Results { get; } = new();
    public ObservableCollection<CustomWaypoint> CustomWaypoints { get; } = new();
    public ObservableCollection<WayfinderIndexRoot> IndexRoots { get; } = new();

    public IReadOnlyList<KindFilterOption> KindFilters { get; } = new List<KindFilterOption>
    {
        new("全部", null),
        new("自定义路标", WayfinderEntryKind.Waypoint),
        new("插件指路", WayfinderEntryKind.PluginRoute),
        new("文件", WayfinderEntryKind.File),
        new("文件夹", WayfinderEntryKind.Folder),
        new("应用", WayfinderEntryKind.Application),
        new("日常提醒", WayfinderEntryKind.Reminder),
        new("专注命令", WayfinderEntryKind.Command)
    };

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

    public KindFilterOption SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (SetProperty(ref _selectedFilter, value))
            {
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
        _selectedFilter = KindFilters[0];

        RebuildIndexCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.WayfinderService is null) return;
            FeedbackMessage = "正在后台重建本机文件、应用与插件索引...";
            await _host.WayfinderService.RebuildIndexAsync();
            FeedbackMessage = $"索引重建完成，共 {_host.WayfinderService.Status.TotalIndexedEntries} 条。";
            ExecuteSearch();
        });

        OpenEntryCommand = new AsyncRelayCommand(async param =>
        {
            if (param is WayfinderEntry entry && _host.WayfinderService is not null)
            {
                var ok = await _host.WayfinderService.OpenEntryAsync(entry);
                FeedbackMessage = ok ? $"已打开/执行：{entry.Title}" : $"无法打开：{entry.TargetPath}";
                ExecuteSearch();
            }
        });

        RevealEntryCommand = new RelayCommand(param =>
        {
            if (param is WayfinderEntry entry && _host.WayfinderService is not null)
            {
                var ok = _host.WayfinderService.RevealInExplorer(entry);
                FeedbackMessage = ok ? $"已在资源管理器定位：{entry.Title}" : "此条目不是本机文件/目录路径，无法在资源管理器定位。";
            }
        });

        CopyPathCommand = new RelayCommand(param =>
        {
            if (param is WayfinderEntry entry && !string.IsNullOrWhiteSpace(entry.TargetPath))
            {
                Clipboard.SetText(entry.TargetPath);
                FeedbackMessage = $"已复制路径到剪贴板：{entry.TargetPath}";
            }
        });

        AddWaypointCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.WayfinderService is null) return;
            if (string.IsNullOrWhiteSpace(NewWpTitle) || string.IsNullOrWhiteSpace(NewWpPath))
            {
                FeedbackMessage = "请填写路标名称与目标路径。";
                return;
            }

            var kws = NewWpKeywords.Split(new[] { ',', '，', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            await _host.WayfinderService.AddCustomWaypointAsync(NewWpTitle, NewWpPath, NewWpCategory, NewWpNote, kws);
            FeedbackMessage = $"已收藏路标「{NewWpTitle}」。";
            NewWpTitle = string.Empty;
            NewWpPath = string.Empty;
            NewWpNote = string.Empty;
            NewWpKeywords = string.Empty;
            RefreshSideLists();
            ExecuteSearch();
        });

        DeleteWaypointCommand = new AsyncRelayCommand(async param =>
        {
            if (param is CustomWaypoint wp && _host.WayfinderService is not null)
            {
                await _host.WayfinderService.DeleteCustomWaypointAsync(wp.Id);
                FeedbackMessage = $"已移除路标「{wp.Title}」。";
                RefreshSideLists();
                ExecuteSearch();
            }
        });

        AddIndexRootCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.WayfinderService is null) return;
            if (string.IsNullOrWhiteSpace(NewRootPath))
            {
                FeedbackMessage = "请填写要索引的文件夹路径。";
                return;
            }
            await _host.WayfinderService.AddIndexRootAsync(NewRootName, NewRootPath, NewRootDepth);
            FeedbackMessage = $"已添加索引目录「{NewRootPath}」，点击「重建索引」生效。";
            NewRootName = string.Empty;
            NewRootPath = string.Empty;
            RefreshSideLists();
        });

        RemoveIndexRootCommand = new AsyncRelayCommand(async param =>
        {
            if (param is WayfinderIndexRoot root && _host.WayfinderService is not null)
            {
                await _host.WayfinderService.RemoveIndexRootAsync(root.Id);
                FeedbackMessage = $"已移除索引目录「{root.DisplayName}」。";
                RefreshSideLists();
            }
        });

        RefreshSideLists();
        if (_host.WayfinderService is not null)
        {
            UpdateIndexStatus(_host.WayfinderService.Status);
        }
        ExecuteSearch();
    }

    public void ApplyExternalQuery(string query)
    {
        _searchQuery = query;
        OnPropertyChanged(nameof(SearchQuery));
        ExecuteSearch();
    }

    public void UpdateIndexStatus(WayfinderIndexStatus status)
    {
        IsIndexing = status.IsIndexing;
        IndexStatusText = status.IsIndexing
            ? "正在扫描索引..."
            : $"已索引 {status.TotalIndexedEntries} 条 | 耗时 {status.LastDurationMs} ms" +
              (status.LastIndexedAt.HasValue ? $" | 更新于 {status.LastIndexedAt.Value:HH:mm:ss}" : string.Empty);
    }

    public void RefreshSideLists()
    {
        CustomWaypoints.Clear();
        IndexRoots.Clear();
        if (_host.WayfinderService is null) return;

        foreach (var wp in _host.WayfinderService.GetCustomWaypoints())
        {
            CustomWaypoints.Add(wp);
        }

        foreach (var root in _host.WayfinderService.GetIndexRoots())
        {
            IndexRoots.Add(root);
        }
    }

    public void ExecuteSearch()
    {
        Results.Clear();
        if (_host.WayfinderService is null) return;

        var limit = string.IsNullOrWhiteSpace(SearchQuery) ? 20 : 50;
        var matches = _host.WayfinderService.Search(SearchQuery, SelectedFilter.Kind, limit: limit);
        foreach (var m in matches)
        {
            Results.Add(m);
        }
    }
}
