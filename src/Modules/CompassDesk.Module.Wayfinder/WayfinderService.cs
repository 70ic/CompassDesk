using System.Collections.Concurrent;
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
    private readonly SemaphoreSlim _rebuildGate = new(1, 1);
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _pendingSourceRefreshes = new(StringComparer.OrdinalIgnoreCase);
    private int _coalesceLoopRunning;
    private sealed record SourceSnapshot(IWayfinderSource Source, IReadOnlyList<WayfinderEntry> Entries);
    private SourceSnapshot[] _liveSnapshot = Array.Empty<SourceSnapshot>();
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
        await _rebuildGate.WaitAsync(ct).ConfigureAwait(false);
        var sw = Stopwatch.StartNew();
        var previous = Status;
        try
        {
            UpdateStatus(new WayfinderIndexStatus
            {
                IsIndexing = true,
                TotalIndexedEntries = previous.TotalIndexedEntries,
                LastIndexedAt = previous.LastIndexedAt
            });
            await _fileSource.RebuildAsync(ct).ConfigureAwait(false);
            await _appSource.RefreshAsync(ct).ConfigureAwait(false);
            var total = await RefreshSnapshotAsync(sw, ct).ConfigureAwait(false);
            _logger.Information("指路索引重建完成: 共 {Total} 条条目，耗时 {ElapsedMs} ms。", total, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            UpdateStatus(new WayfinderIndexStatus
            {
                TotalIndexedEntries = Status.TotalIndexedEntries,
                LastIndexedAt = previous.LastIndexedAt,
                LastDurationMs = previous.LastDurationMs,
                LastError = previous.LastError
            });
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "重建指路索引失败。");
            UpdateStatus(new WayfinderIndexStatus
            {
                TotalIndexedEntries = Status.TotalIndexedEntries,
                LastIndexedAt = previous.LastIndexedAt,
                LastDurationMs = sw.ElapsedMilliseconds,
                LastError = ex.Message
            });
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    // 最差的命中位于堆顶。同分、同标题时保留原索引顺序。
    private readonly record struct SearchRank(int Score, string Title, int Position) : IComparable<SearchRank>
    {
        public int CompareTo(SearchRank other)
        {
            int result = Score.CompareTo(other.Score);
            if (result != 0) return result;
            result = StringComparer.OrdinalIgnoreCase.Compare(other.Title, Title);
            return result != 0 ? result : other.Position.CompareTo(Position);
        }
    }

    public IReadOnlyList<WayfinderEntry> Search(string query, WayfinderEntryKind? kindFilter = null, int limit = 80)
    {
        SourceSnapshot[] snapshot;
        lock (_lock)
        {
            snapshot = _liveSnapshot;
        }

        limit = Math.Max(1, limit);
        var prepared = new WayfinderScoring.SearchQuery(query);
        var best = new PriorityQueue<WayfinderEntry, SearchRank>(Math.Min(limit, 128));
        var position = 0;
        foreach (var (_, entries) in snapshot)
        {
            foreach (var entry in entries)
            {
                if (kindFilter.HasValue && entry.Kind != kindFilter.Value) continue;
                var score = WayfinderScoring.Score(entry, prepared);
                if (score == 0) continue;

                var rank = new SearchRank(score, entry.Title ?? string.Empty, position++);
                if (best.Count < limit)
                    best.Enqueue(entry, rank);
                else
                    best.EnqueueDequeue(entry, rank);
            }
        }

        var results = new WayfinderEntry[best.Count];
        while (best.TryDequeue(out var entry, out var rank))
        {
            results[best.Count] = entry.CloneWithScore(rank.Score);
        }
        return results;
    }

    public async Task<bool> OpenEntryAsync(WayfinderEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        ct.ThrowIfCancellationRequested();
        IWayfinderSource? owner;
        SourceSnapshot[] previous;
        lock (_lock)
        {
            previous = _liveSnapshot;
            owner = _sources.FirstOrDefault(s => string.Equals(s.SourceId, entry.SourceId, StringComparison.OrdinalIgnoreCase));
        }

        try
        {
            if (owner is not null && owner.CanExecute(entry))
            {
                _logger.Information("通过源 {SourceId} 执行指路条目: {Title}", owner.SourceId, entry.Title);
                var ok = await owner.ExecuteAsync(entry, ct).ConfigureAwait(false);
                if (ReferenceEquals(previous, Volatile.Read(ref _liveSnapshot)))
                    await RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
                return ok;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Error(ex, "执行指路源 {SourceId} 的条目失败。", entry.SourceId);
            return false;
        }

        if (string.IsNullOrWhiteSpace(entry.TargetPath) ||
            entry.TargetPath.StartsWith("compassdesk:", StringComparison.OrdinalIgnoreCase))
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
        if (entry is null || string.IsNullOrWhiteSpace(entry.TargetPath) || entry.TargetPath.Contains("://", StringComparison.Ordinal))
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
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            throw new ArgumentException("索引目录路径不能为空。", nameof(rootPath));
        }

        var trimmedRoot = rootPath.Trim();
        var fallbackName = Path.GetFileName(trimmedRoot.TrimEnd('\\', '/'));
        var root = new WayfinderIndexRoot
        {
            Id = Guid.NewGuid().ToString("N"),
            DisplayName = string.IsNullOrWhiteSpace(displayName)
                ? (string.IsNullOrWhiteSpace(fallbackName) ? trimmedRoot : fallbackName)
                : displayName.Trim(),
            RootPath = trimmedRoot,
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

    public Task<int> RefreshSnapshotFromSourcesAsync(CancellationToken ct = default) =>
        RefreshSnapshotAsync(null, ct);

    internal Task<int> RefreshSourceAsync(string sourceId) =>
        RefreshSnapshotAsync(null, CancellationToken.None, sourceId);

    internal void RequestSourceRefresh(string sourceId)
    {
        if (string.IsNullOrWhiteSpace(sourceId)) return;
        _pendingSourceRefreshes[sourceId] = 0;
        if (Interlocked.CompareExchange(ref _coalesceLoopRunning, 1, 0) != 0)
        {
            return;
        }

        // Start draining synchronously up to the first real await so single mutations
        // (e.g. AddAsync -> Search) stay immediately visible while bursts still coalesce.
        _ = DrainPendingSourceRefreshesAsync();
    }

    private async Task DrainPendingSourceRefreshesAsync()
    {
        try
        {
            while (true)
            {
                var keys = _pendingSourceRefreshes.Keys.ToArray();
                if (keys.Length == 0)
                {
                    break;
                }

                foreach (var key in keys)
                {
                    _pendingSourceRefreshes.TryRemove(key, out _);
                    try
                    {
                        await RefreshSourceAsync(key).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warning(ex, "合并刷新指路源 {SourceId} 失败。", key);
                    }
                }
            }
        }
        finally
        {
            Volatile.Write(ref _coalesceLoopRunning, 0);
            if (!_pendingSourceRefreshes.IsEmpty)
            {
                RequestSourceRefresh(_pendingSourceRefreshes.Keys.FirstOrDefault() ?? string.Empty);
            }
        }
    }

    private async Task<int> RefreshSnapshotAsync(Stopwatch? rebuild, CancellationToken ct, string? changedSourceId = null)
    {
        await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
        WayfinderIndexStatus status;
        try
        {
            var sources = GetRegisteredSources();
            var snapshot = new List<SourceSnapshot>(sources.Count);
            var previous = _liveSnapshot;
            var count = 0;
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                if (changedSourceId is not null && source.SourceId != changedSourceId &&
                    Array.Find(previous, s => ReferenceEquals(s.Source, source)) is { } cached)
                {
                    snapshot.Add(cached);
                    count += cached.Entries.Count;
                    continue;
                }

                try
                {
                    var items = await source.GetEntriesAsync(ct).ConfigureAwait(false);
                    // 文件和应用源整批替换缓存。其他源可能复用列表，先固定其内容。
                    var entries = source == _fileSource || source == _appSource
                        ? items : items.Where(e => e is not null).ToArray();
                    snapshot.Add(new SourceSnapshot(source, entries));
                    count += entries.Count;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    _logger.Error(ex, "读取指路源 {SourceId} ({Name}) 失败（已隔离）", source.SourceId, source.DisplayName);
                }
            }

            ct.ThrowIfCancellationRequested();
            rebuild?.Stop();
            lock (_lock)
            {
                _liveSnapshot = snapshot.ToArray();
                status = _status = new WayfinderIndexStatus
                {
                    IsIndexing = rebuild is null && _status.IsIndexing,
                    TotalIndexedEntries = count,
                    LastIndexedAt = rebuild is null ? _status.LastIndexedAt ?? DateTimeOffset.Now : DateTimeOffset.Now,
                    LastDurationMs = rebuild?.ElapsedMilliseconds ?? _status.LastDurationMs,
                    LastError = rebuild is null ? _status.LastError : null
                };
            }
        }
        finally
        {
            _refreshGate.Release();
        }

        _eventBus.Publish(new WayfinderIndexUpdatedEvent(status));
        return status.TotalIndexedEntries;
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
