using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;
using Serilog;

namespace CompassDesk.Module.Wayfinder;

public sealed class StartMenuAppSource : IWayfinderSource
{
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private IReadOnlyList<WayfinderEntry> _cached = Array.Empty<WayfinderEntry>();
    private static readonly EnumerationOptions ScanOptions = new()
    {
        AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint,
        IgnoreInaccessible = true
    };

    public string SourceId => "builtin.apps";
    public string DisplayName => "开始菜单应用索引";

    public StartMenuAppSource(ILogger logger)
    {
        _logger = logger;
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var results = new List<WayfinderEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await Task.Run(() =>
        {
            var roots = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms)
            }.Where(p => !string.IsNullOrWhiteSpace(p) && Directory.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase);

            foreach (var root in roots)
            {
                ct.ThrowIfCancellationRequested();
                ScanShortcuts(root, results, seen, ct);
            }
        }, ct).ConfigureAwait(false);

        lock (_lock)
        {
            _cached = results.AsReadOnly();
        }
        _logger.Debug("已扫描开始菜单应用快捷方式: {Count} 个", results.Count);
    }

    public Task<IReadOnlyList<WayfinderEntry>> GetEntriesAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            return Task.FromResult(_cached);
        }
    }

    public bool CanExecute(WayfinderEntry entry) => false;

    public Task<bool> ExecuteAsync(WayfinderEntry entry, CancellationToken ct = default) => Task.FromResult(false);

    private void ScanShortcuts(string root, List<WayfinderEntry> results, HashSet<string> seen, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(root);

        while (stack.Count > 0 && results.Count < 40)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir, "*", ScanOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    stack.Push(sub);
                }

                foreach (var file in Directory.EnumerateFiles(dir, "*.lnk", ScanOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    if (results.Count >= 40) break;

                    var name = Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrWhiteSpace(name) ||
                        name.Contains("Uninstall", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("卸载", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Help", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("帮助", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Readme", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Manual", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Website", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains("Documentation", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (!seen.Add(name))
                    {
                        continue;
                    }

                    results.Add(new WayfinderEntry
                    {
                        Id = $"app:{file}",
                        Title = name,
                        Subtitle = file,
                        TargetPath = file,
                        Kind = WayfinderEntryKind.Application,
                        Category = "应用",
                        BreadcrumbGuide = WayfinderScoring.BuildBreadcrumb(file),
                        GuideNote = "Windows 开始菜单快捷方式，回车可直接启动",
                        Keywords = new List<string> { "app", "应用", "程序", name },
                        SourceId = SourceId,
                        SourceName = DisplayName
                    });
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                _logger.Debug("扫描开始菜单目录跳过 {Dir}: {Msg}", dir, ex.Message);
            }
        }
    }
}
