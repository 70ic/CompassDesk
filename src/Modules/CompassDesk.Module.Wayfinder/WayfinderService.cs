using System.Diagnostics;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using Serilog;

namespace CompassDesk.Module.Wayfinder;

public sealed class WayfinderService : IWayfinderService, IWayfinderRegistry
{
    private readonly IWorkspaceConfigService _configService;
    private readonly IEventBus _eventBus;
    private readonly ILogger _logger;
    private readonly CustomWaypointSource _waypointSource;
    private readonly LocalFileIndexSource _fileSource;
    private readonly StartMenuAppSource _appSource;

    private readonly object _lock = new();
    private readonly List<IWayfinderSource> _sources = new();
    private List<WayfinderEntry> _liveSnapshot = new();
    private WayfinderIndexStatus _status = new();

    public WayfinderIndexStatus Status
    {
        get
        {
            lock (_lock)
            {
                return _status;
            }
        }
    }

    public WayfinderService(
        string dataDirectory,
        string logDirectory,
        IWorkspaceConfigService configService,
        IEventBus eventBus,
        ILogger logger)
    {
        _configService = configService;
        _eventBus = eventBus;
        _logger = logger;
        _waypointSource = new CustomWaypointSource(dataDirectory, logDirectory, logger);
        _fileSource = new LocalFileIndexSource(dataDirectory, configService, logger);
        _appSource = new StartMenuAppSource(logger);

        RegisterSource(_waypointSource);
        RegisterSource(_fileSource);
        RegisterSource(_appSource);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _waypointSource.InitializeAsync(ct).ConfigureAwait(false);
        await _fileSource.LoadCacheAsync(ct).ConfigureAwait(false);
        await RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
    }

    public void RegisterSource(IWayfinderSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_lock)
        {
            _sources.RemoveAll(s => string.Equals(s.SourceId, source.SourceId, StringComparison.OrdinalIgnoreCase));
            _sources.Add(source);
        }
        _logger.Debug("已注册指路索引源: {SourceId} ({DisplayName})", source.SourceId, source.DisplayName);
    }

    public void UnregisterSource(string sourceId)
    {
        int removed;
        lock (_lock)
        {
            removed = _sources.RemoveAll(s => string.Equals(s.SourceId, sourceId, StringComparison.OrdinalIgnoreCase));
        }
        if (removed > 0)
        {
            _logger.Debug("已注销指路索引源: {SourceId}", sourceId);
        }
    }

    public IReadOnlyList<IWayfinderSource> GetRegisteredSources()
    {
        lock (_lock)
        {
            return _sources.ToList();
        }
    }

    public async Task RebuildIndexAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        UpdateStatus(new WayfinderIndexStatus
        {
            IsIndexing = true,
            TotalIndexedEntries = _liveSnapshot.Count,
            LastIndexedAt = Status.LastIndexedAt
        });

        try
        {
            await _fileSource.RebuildAsync(ct).ConfigureAwait(false);
            await _appSource.RefreshAsync(ct).ConfigureAwait(false);
            var total = await RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);

            sw.Stop();
            var completedStatus = new WayfinderIndexStatus
            {
                IsIndexing = false,
                TotalIndexedEntries = total,
                LastIndexedAt = DateTimeOffset.Now,
                LastDurationMs = sw.ElapsedMilliseconds
            };
            UpdateStatus(completedStatus);

            _logger.Information("指路索引重建完成: 共 {Total} 条条目，耗时 {ElapsedMs} ms。", total, sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            _logger.Error(ex, "重建指路索引失败。");
            UpdateStatus(new WayfinderIndexStatus
            {
                IsIndexing = false,
                TotalIndexedEntries = _liveSnapshot.Count,
                LastIndexedAt = DateTimeOffset.Now,
                LastDurationMs = sw.ElapsedMilliseconds,
                LastError = ex.Message
            });
        }
    }

    public IReadOnlyList<WayfinderEntry> Search(string query, WayfinderEntryKind? kindFilter = null, int limit = 80)
    {
        List<WayfinderEntry> snapshot;
        lock (_lock)
        {
            snapshot = _liveSnapshot.ToList();
        }

        // 确保动态来源（提醒/插件/路标）在未完整重建索引时也能即时搜索到
        var hasDynamic = _sources.Any(s => s.SourceId is not "builtin.files" and not "builtin.apps");
        if (hasDynamic && snapshot.Count == 0)
        {
            _ = RefreshSnapshotFromSourcesAsync(CancellationToken.None);
        }

        IEnumerable<WayfinderEntry> candidates = snapshot;
        if (kindFilter.HasValue)
        {
            candidates = candidates.Where(e => e.Kind == kindFilter.Value);
        }

        var scored = candidates
            .Select(e => (Entry: e, Score: WayfinderScoring.Score(e, query)))
            .Where(x => string.IsNullOrWhiteSpace(query) || x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Entry.Title, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, limit))
            .Select(x => x.Entry.CloneWithScore(x.Score))
            .ToList();

        return scored;
    }

    public async Task<bool> OpenEntryAsync(WayfinderEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        IWayfinderSource? owner;
        lock (_lock)
        {
            owner = _sources.FirstOrDefault(s => string.Equals(s.SourceId, entry.SourceId, StringComparison.OrdinalIgnoreCase));
        }

        if (owner is not null && owner.CanExecute(entry))
        {
            _logger.Information("通过源 {SourceId} 执行指路条目: {Title}", owner.SourceId, entry.Title);
            var ok = await owner.ExecuteAsync(entry, ct).ConfigureAwait(false);
            await RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
            return ok;
        }

        if (string.IsNullOrWhiteSpace(entry.TargetPath))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = entry.TargetPath,
                UseShellExecute = true
            });
            _logger.Information("已打开指路目标: {Title} ({Path})", entry.Title, entry.TargetPath);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "打开指路目标失败: {Path}", entry.TargetPath);
            return false;
        }
    }

    public bool RevealInExplorer(WayfinderEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.TargetPath) || entry.TargetPath.Contains("://", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            if (Directory.Exists(entry.TargetPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{entry.TargetPath}\"") { UseShellExecute = true });
                _logger.Information("已在资源管理器中定位目录: {Path}", entry.TargetPath);
                return true;
            }

            if (File.Exists(entry.TargetPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{entry.TargetPath}\"") { UseShellExecute = true });
                _logger.Information("已在资源管理器中定位文件: {Path}", entry.TargetPath);
                return true;
            }

            _logger.Warning("目标路径不存在，无法在资源管理器中定位: {Path}", entry.TargetPath);
            return false;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "资源管理器定位失败: {Path}", entry.TargetPath);
            return false;
        }
    }

    public IReadOnlyList<CustomWaypoint> GetCustomWaypoints() => _waypointSource.GetAll();

    public async Task<CustomWaypoint> AddCustomWaypointAsync(
        string title,
        string targetPath,
        string category,
        string guideNote,
        IEnumerable<string>? keywords = null,
        bool pinnedToOverview = true,
        CancellationToken ct = default)
    {
        var wp = await _waypointSource.AddAsync(title, targetPath, category, guideNote, keywords, pinnedToOverview, ct).ConfigureAwait(false);
        await RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
        return wp;
    }

    public async Task<bool> DeleteCustomWaypointAsync(string id, CancellationToken ct = default)
    {
        var ok = await _waypointSource.DeleteAsync(id, ct).ConfigureAwait(false);
        if (ok)
        {
            await RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
        }
        return ok;
    }

    public IReadOnlyList<WayfinderIndexRoot> GetIndexRoots() => _configService.Current.WayfinderRoots;

    public async Task<WayfinderIndexRoot> AddIndexRootAsync(string displayName, string rootPath, int maxDepth = 2, CancellationToken ct = default)
    {
        var root = new WayfinderIndexRoot
        {
            Id = Guid.NewGuid().ToString("N"),
            DisplayName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(rootPath.TrimEnd('\\', '/')) : displayName.Trim(),
            RootPath = rootPath.Trim(),
            MaxDepth = Math.Clamp(maxDepth, 0, 8),
            Enabled = true
        };

        await _configService.UpdateAsync(cfg => cfg.WayfinderRoots.Add(root), ct).ConfigureAwait(false);
        _logger.Information("已添加索引目录: {Name} ({Path}, 深度={Depth})", root.DisplayName, root.RootPath, root.MaxDepth);
        return root;
    }

    public async Task<bool> RemoveIndexRootAsync(string id, CancellationToken ct = default)
    {
        bool removed = false;
        await _configService.UpdateAsync(cfg =>
        {
            removed = cfg.WayfinderRoots.RemoveAll(r => r.Id == id) > 0;
        }, ct).ConfigureAwait(false);
        return removed;
    }

    public async Task<bool> ToggleIndexRootAsync(string id, bool enabled, CancellationToken ct = default)
    {
        bool updated = false;
        await _configService.UpdateAsync(cfg =>
        {
            var root = cfg.WayfinderRoots.FirstOrDefault(r => r.Id == id);
            if (root is not null)
            {
                root.Enabled = enabled;
                updated = true;
            }
        }, ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<int> RefreshSnapshotFromSourcesAsync(CancellationToken ct = default)
    {
        List<IWayfinderSource> sources;
        lock (_lock)
        {
            sources = _sources.ToList();
        }

        var merged = new List<WayfinderEntry>();
        foreach (var source in sources)
        {
            try
            {
                var items = await source.GetEntriesAsync(ct).ConfigureAwait(false);
                merged.AddRange(items);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "读取指路源 {SourceId} ({Name}) 失败（已隔离）", source.SourceId, source.DisplayName);
            }
        }

        lock (_lock)
        {
            _liveSnapshot = merged;
            _status = new WayfinderIndexStatus
            {
                IsIndexing = _status.IsIndexing,
                TotalIndexedEntries = merged.Count,
                LastIndexedAt = _status.LastIndexedAt ?? DateTimeOffset.Now,
                LastDurationMs = _status.LastDurationMs,
                LastError = _status.LastError
            };
        }

        _eventBus.Publish(new WayfinderIndexUpdatedEvent(Status));
        return merged.Count;
    }

    private void UpdateStatus(WayfinderIndexStatus status)
    {
        lock (_lock)
        {
            _status = status;
        }
        _eventBus.Publish(new WayfinderIndexUpdatedEvent(status));
    }
}
