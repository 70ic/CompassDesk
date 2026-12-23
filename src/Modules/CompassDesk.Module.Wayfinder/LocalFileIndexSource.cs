using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;
using CompassDesk.Contracts.Storage;
using Serilog;

namespace CompassDesk.Module.Wayfinder;

public sealed class LocalFileIndexSource : IWayfinderSource
{
    public const int MaxEntriesPerRoot = 3000;

    private readonly string _cachePath;
    private readonly IWorkspaceConfigService _configService;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private IReadOnlyList<WayfinderEntry> _cachedEntries = Array.Empty<WayfinderEntry>();
    private bool _hasCache;
    private static readonly EnumerationOptions Directories = new()
    {
        AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
        IgnoreInaccessible = true
    };
    private static readonly EnumerationOptions Files = new()
    {
        AttributesToSkip = FileAttributes.System,
        IgnoreInaccessible = true
    };

    public string SourceId => "builtin.files";
    public string DisplayName => "本机文件与目录索引";

    public LocalFileIndexSource(string dataDirectory, IWorkspaceConfigService configService, ILogger logger)
    {
        Directory.CreateDirectory(dataDirectory);
        _cachePath = Path.Combine(dataDirectory, "wayfinder-index.json");
        _configService = configService;
        _logger = logger;
    }

    public async Task LoadCacheAsync(CancellationToken ct = default)
    {
        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cached = await JsonFileStore.LoadAsync<List<WayfinderEntry>>(_cachePath, ct).ConfigureAwait(false);
            if (cached is not null)
            {
                lock (_lock)
                {
                    _hasCache = cached.RemoveAll(e => e is null) == 0;
                    _cachedEntries = cached.AsReadOnly();
                }
                _logger.Information("已从缓存载入 {Count} 条本机索引条目。", cached.Count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Warning(ex, "读取索引缓存失败，将在重建索引时重新生成: {Path}", _cachePath);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    public async Task<int> RebuildAsync(CancellationToken ct = default)
    {
        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var roots = _configService.Current.WayfinderRoots.Where(r => r.Enabled).ToList();
            IReadOnlyList<WayfinderEntry> previous;
            bool hasCache;
            lock (_lock)
            {
                previous = _cachedEntries;
                hasCache = _hasCache;
            }
            var collected = new List<WayfinderEntry>(previous.Count);

            await Task.Run(() =>
            {
                foreach (var root in roots)
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(root.RootPath) || !Directory.Exists(root.RootPath))
                    {
                        _logger.Warning("跳过不存在的索引根目录: {Name} ({Path})", root.DisplayName, root.RootPath);
                        continue;
                    }

                    var before = collected.Count;
                    ScanRoot(root, collected, ct);
                    _logger.Debug("已扫描索引目录 {Name}: 新增 {Count} 条", root.DisplayName, collected.Count - before);
                }
            }, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            if (!hasCache || previous.Count != collected.Count || !File.Exists(_cachePath) || !CacheMatches(previous, collected))
            {
                await JsonFileStore.SaveAsync(_cachePath, collected, ct).ConfigureAwait(false);
            }
            lock (_lock)
            {
                _cachedEntries = collected.AsReadOnly();
                _hasCache = true;
            }
            return collected.Count;
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private static bool CacheMatches(IReadOnlyList<WayfinderEntry> previous, List<WayfinderEntry> current)
    {
        for (int i = 0; i < current.Count; i++)
        {
            var old = previous[i];
            var item = current[i];
            if (old.Id != item.Id || old.Kind != item.Kind || old.LastModified != item.LastModified ||
                old.Title != item.Title || old.Subtitle != item.Subtitle || old.TargetPath != item.TargetPath ||
                old.Category != item.Category || old.GuideNote != item.GuideNote ||
                old.BreadcrumbGuide != item.BreadcrumbGuide || old.SourceId != item.SourceId ||
                old.SourceName != item.SourceName || old.Keywords is null || !old.Keywords.SequenceEqual(item.Keywords))
                return false;
        }
        return true;
    }

    public Task<IReadOnlyList<WayfinderEntry>> GetEntriesAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_cachedEntries);
        }
    }

    public bool CanExecute(WayfinderEntry entry) => false;

    public Task<bool> ExecuteAsync(WayfinderEntry entry, CancellationToken ct = default) => Task.FromResult(false);

    private void ScanRoot(WayfinderIndexRoot root, List<WayfinderEntry> target, CancellationToken ct)
    {
        var excludes = new HashSet<string>(root.ExcludeDirectories ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        var extensions = new HashSet<string>(
            (root.IncludeExtensions ?? Enumerable.Empty<string>())
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e.StartsWith('.') ? e : $".{e}"),
            StringComparer.OrdinalIgnoreCase);

        var maxDepth = Math.Clamp(root.MaxDepth, 0, 8);
        var queue = new Queue<(DirectoryInfo Directory, int Depth)>();
        queue.Enqueue((new DirectoryInfo(root.RootPath), 0));
        var end = target.Count + MaxEntriesPerRoot;

        while (queue.Count > 0 && target.Count < end)
        {
            ct.ThrowIfCancellationRequested();
            var (currentDir, depth) = queue.Dequeue();

            try
            {
                // 使用枚举时已取得的元数据，避免每条路径再次访问文件系统。
                foreach (var info in currentDir.EnumerateDirectories("*", Directories))
                {
                    ct.ThrowIfCancellationRequested();
                    if (excludes.Contains(info.Name)) continue;

                    var dir = info.FullName;
                    target.Add(new WayfinderEntry
                    {
                        Id = $"dir:{dir}",
                        Title = info.Name,
                        Subtitle = dir,
                        TargetPath = dir,
                        Kind = WayfinderEntryKind.Folder,
                        Category = root.DisplayName,
                        BreadcrumbGuide = WayfinderScoring.BuildBreadcrumb(dir),
                        GuideNote = $"位于「{root.DisplayName}」索引下的文件夹（深度 {depth + 1}）",
                        Keywords = new List<string> { root.DisplayName, "文件夹", "folder" },
                        SourceId = SourceId,
                        SourceName = DisplayName,
                        LastModified = info.LastWriteTime
                    });
                    if (target.Count == end) return;
                    if (depth < maxDepth) queue.Enqueue((info, depth + 1));
                }

                foreach (var info in currentDir.EnumerateFiles("*", Files))
                {
                    ct.ThrowIfCancellationRequested();
                    var extension = info.Extension;
                    if (extensions.Count > 0 && !extensions.Contains(extension)) continue;

                    var file = info.FullName;
                    var suffix = extension.TrimStart('.');
                    target.Add(new WayfinderEntry
                    {
                        Id = $"file:{file}",
                        Title = info.Name,
                        Subtitle = currentDir.FullName,
                        TargetPath = file,
                        Kind = WayfinderEntryKind.File,
                        Category = root.DisplayName,
                        BreadcrumbGuide = WayfinderScoring.BuildBreadcrumb(file),
                        GuideNote = string.IsNullOrWhiteSpace(extension)
                            ? $"位于「{root.DisplayName}」的文件"
                            : $"{suffix.ToUpperInvariant()} 文件 · {FormatBytes(info.Length)}",
                        Keywords = new List<string> { root.DisplayName, suffix },
                        SourceId = SourceId,
                        SourceName = DisplayName,
                        LastModified = info.LastWriteTime
                    });
                    if (target.Count == end) return;
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.Debug("无法枚举目录 {Dir}: {Message}", currentDir.FullName, ex.Message);
            }
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }
}
