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
    private List<WayfinderEntry> _cachedEntries = new();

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
        try
        {
            var cached = await JsonFileStore.LoadAsync<List<WayfinderEntry>>(_cachePath, ct).ConfigureAwait(false);
            if (cached is not null)
            {
                lock (_lock)
                {
                    _cachedEntries = cached;
                }
                _logger.Information("已从缓存载入 {Count} 条本机索引条目。", cached.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "读取索引缓存失败，将在重建索引时重新生成: {Path}", _cachePath);
        }
    }

    public async Task<int> RebuildAsync(CancellationToken ct = default)
    {
        var roots = _configService.Current.WayfinderRoots.Where(r => r.Enabled).ToList();
        var collected = new List<WayfinderEntry>();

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

        lock (_lock)
        {
            _cachedEntries = collected;
        }

        await JsonFileStore.SaveAsync(_cachePath, collected, ct).ConfigureAwait(false);
        return collected.Count;
    }

    public Task<IReadOnlyList<WayfinderEntry>> GetEntriesAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            return Task.FromResult<IReadOnlyList<WayfinderEntry>>(_cachedEntries.ToList());
        }
    }

    public bool CanExecute(WayfinderEntry entry) => false;

    public Task<bool> ExecuteAsync(WayfinderEntry entry, CancellationToken ct = default) => Task.FromResult(false);

    private void ScanRoot(WayfinderIndexRoot root, List<WayfinderEntry> target, CancellationToken ct)
    {
        var excludes = new HashSet<string>(root.ExcludeDirectories, StringComparer.OrdinalIgnoreCase);
        var extensions = new HashSet<string>(
            root.IncludeExtensions
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e.StartsWith('.') ? e : $".{e}"),
            StringComparer.OrdinalIgnoreCase);

        var maxDepth = Math.Clamp(root.MaxDepth, 0, 8);
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root.RootPath, 0));
        var countForRoot = 0;

        while (queue.Count > 0 && countForRoot < MaxEntriesPerRoot)
        {
            ct.ThrowIfCancellationRequested();
            var (currentDir, depth) = queue.Dequeue();

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.Debug("无权限或无法枚举目录 {Dir}: {Message}", currentDir, ex.Message);
                continue;
            }

            foreach (var dir in subDirs)
            {
                if (countForRoot >= MaxEntriesPerRoot)
                {
                    break;
                }

                var info = new DirectoryInfo(dir);
                if (excludes.Contains(info.Name) ||
                    info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    info.Attributes.HasFlag(FileAttributes.System))
                {
                    continue;
                }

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
                countForRoot++;

                if (depth < maxDepth)
                {
                    queue.Enqueue((dir, depth + 1));
                }
            }

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(currentDir);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.Debug("无权限或无法枚举文件 {Dir}: {Message}", currentDir, ex.Message);
                continue;
            }

            foreach (var file in files)
            {
                if (countForRoot >= MaxEntriesPerRoot)
                {
                    break;
                }

                var info = new FileInfo(file);
                if (extensions.Count > 0 && !extensions.Contains(info.Extension))
                {
                    continue;
                }

                if (info.Attributes.HasFlag(FileAttributes.System))
                {
                    continue;
                }

                target.Add(new WayfinderEntry
                {
                    Id = $"file:{file}",
                    Title = info.Name,
                    Subtitle = info.DirectoryName ?? file,
                    TargetPath = file,
                    Kind = WayfinderEntryKind.File,
                    Category = root.DisplayName,
                    BreadcrumbGuide = WayfinderScoring.BuildBreadcrumb(file),
                    GuideNote = string.IsNullOrWhiteSpace(info.Extension)
                        ? $"位于「{root.DisplayName}」的文件"
                        : $"{info.Extension.TrimStart('.').ToUpperInvariant()} 文件 · {FormatBytes(info.Length)}",
                    Keywords = new List<string> { root.DisplayName, info.Extension.TrimStart('.') },
                    SourceId = SourceId,
                    SourceName = DisplayName,
                    LastModified = info.LastWriteTime
                });
                countForRoot++;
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
