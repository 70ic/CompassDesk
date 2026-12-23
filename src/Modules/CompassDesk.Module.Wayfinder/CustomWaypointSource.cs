using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;
using CompassDesk.Contracts.Storage;
using Serilog;

namespace CompassDesk.Module.Wayfinder;

public sealed class CustomWaypointSource : IWayfinderSource
{
    private readonly string _storagePath;
    private readonly string _dataDirectory;
    private readonly string _logDirectory;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private List<CustomWaypoint> _waypoints = new();

    public string SourceId => "builtin.waypoints";
    public string DisplayName => "自定义路标";

    public CustomWaypointSource(string dataDirectory, string logDirectory, ILogger logger)
    {
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _logDirectory = Path.GetFullPath(logDirectory);
        Directory.CreateDirectory(_dataDirectory);
        _storagePath = Path.Combine(_dataDirectory, "waypoints.json");
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        try
        {
            var loaded = await JsonFileStore.LoadAsync<List<CustomWaypoint>>(_storagePath, ct).ConfigureAwait(false);
            loaded?.RemoveAll(w => w is null);
            if (loaded is not null)
            {
                foreach (var waypoint in loaded) waypoint.Keywords ??= new();
            }
            if (loaded is null)
            {
                loaded = CreateInitialWaypoints();
                lock (_lock)
                {
                    _waypoints = loaded;
                }
                await SaveAsync(ct).ConfigureAwait(false);
                _logger.Information("首次启动已初始化 {Count} 个示例自定义路标。", loaded.Count);
            }
            else
            {
                lock (_lock)
                {
                    _waypoints = loaded;
                }
                _logger.Information("已加载 {Count} 个自定义路标。", loaded.Count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Error(ex, "读取自定义路标文件失败: {Path}", _storagePath);
            lock (_lock)
            {
                _waypoints = new List<CustomWaypoint>();
            }
        }
    }

    public IReadOnlyList<CustomWaypoint> GetAll()
    {
        lock (_lock)
        {
            return _waypoints.Select(w => w.Clone()).OrderByDescending(w => w.PinnedToOverview).ThenBy(w => w.Title).ToList();
        }
    }

    public async Task<CustomWaypoint> AddAsync(
        string title,
        string targetPath,
        string category,
        string guideNote,
        IEnumerable<string>? keywords = null,
        bool pinnedToOverview = true,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("路标标题不能为空。", nameof(title));
        }
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new ArgumentException("路标目标路径不能为空。", nameof(targetPath));
        }

        var wp = new CustomWaypoint
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = title.Trim(),
            TargetPath = targetPath.Trim(),
            Category = string.IsNullOrWhiteSpace(category) ? "常用路标" : category.Trim(),
            GuideNote = (guideNote ?? string.Empty).Trim(),
            Keywords = keywords?.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).Distinct().ToList() ?? new List<string>(),
            PinnedToOverview = pinnedToOverview,
            CreatedAt = DateTimeOffset.Now
        };

        lock (_lock)
        {
            _waypoints.Add(wp);
        }

        await SaveAsync(ct).ConfigureAwait(false);
        _logger.Information("新增自定义路标: {Title} -> {Path}", wp.Title, wp.TargetPath);
        return wp.Clone();
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        int removed;
        lock (_lock)
        {
            removed = _waypoints.RemoveAll(w => w.Id == id);
        }

        if (removed > 0)
        {
            await SaveAsync(ct).ConfigureAwait(false);
            _logger.Information("删除自定义路标: {Id}", id);
            return true;
        }

        return false;
    }

    public Task<IReadOnlyList<WayfinderEntry>> GetEntriesAsync(CancellationToken ct = default)
    {
        var list = GetAll().Select(w => new WayfinderEntry
        {
            Id = $"waypoint:{w.Id}",
            Title = w.Title,
            Subtitle = w.TargetPath,
            TargetPath = w.TargetPath,
            Kind = WayfinderEntryKind.Waypoint,
            Category = w.Category,
            BreadcrumbGuide = WayfinderScoring.BuildBreadcrumb(w.TargetPath),
            GuideNote = string.IsNullOrWhiteSpace(w.GuideNote) ? "用户收藏的常用路标" : w.GuideNote,
            Keywords = new List<string>(w.Keywords) { "路标", "waypoint", w.Category },
            SourceId = SourceId,
            SourceName = DisplayName,
            LastModified = w.CreatedAt
        }).ToList();

        return Task.FromResult<IReadOnlyList<WayfinderEntry>>(list);
    }

    public bool CanExecute(WayfinderEntry entry) => false;

    public Task<bool> ExecuteAsync(WayfinderEntry entry, CancellationToken ct = default) => Task.FromResult(false);

    private async Task SaveAsync(CancellationToken ct)
    {
        await _saveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<CustomWaypoint> snapshot;
            lock (_lock)
            {
                snapshot = _waypoints.Select(w => w.Clone()).ToList();
            }
            await JsonFileStore.SaveAsync(_storagePath, snapshot, ct).ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private List<CustomWaypoint> CreateInitialWaypoints() => new()
    {
        new CustomWaypoint
        {
            Id = "wp.logs",
            Title = "日志目录",
            TargetPath = _logDirectory,
            Category = "常用",
            GuideNote = "Serilog 日志目录",
            Keywords = new List<string> { "logs", "serilog", "日志" },
            PinnedToOverview = true
        }
    };
}
