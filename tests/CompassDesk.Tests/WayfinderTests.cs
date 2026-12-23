using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using CompassDesk.Core.Config;
using CompassDesk.Core.Events;
using CompassDesk.Diagnostics;
using CompassDesk.Module.Wayfinder;
using Xunit;

namespace CompassDesk.Tests;

public sealed class WayfinderTests
{
    [Fact]
    public void Scoring_RanksExactAbovePrefixAndContains_AndBuildsBreadcrumb()
    {
        var exact = new WayfinderEntry { Title = "notes", TargetPath = @"C:\a\notes" };
        var prefix = new WayfinderEntry { Title = "notes-backup", TargetPath = @"C:\a\notes-backup" };
        var pathOnly = new WayfinderEntry { Title = "other", TargetPath = @"C:\notes\file.txt" };

        Assert.True(WayfinderScoring.Score(exact, "notes") > WayfinderScoring.Score(prefix, "notes"));
        Assert.True(WayfinderScoring.Score(prefix, "notes") > WayfinderScoring.Score(pathOnly, "notes"));

        var crumb = WayfinderScoring.BuildBreadcrumb(@"F:\Documents\dsh workspace\CompassDesk");
        Assert.Equal("F: › Documents › dsh workspace › CompassDesk", crumb);

        var deepCrumb = WayfinderScoring.BuildBreadcrumb(@"C:\a\b\c\d\e\f\g\file.txt");
        Assert.Equal("C: › a › … › g › file.txt", deepCrumb);

        var urlCrumb = WayfinderScoring.BuildBreadcrumb("compassdesk://zone/focus/start");
        Assert.Equal("compassdesk › zone›focus›start", urlCrumb);
    }

    [Fact]
    public void Scoring_MatchesAcrossFieldsAndPrefersExactKeywords()
    {
        var item = new WayfinderEntry
        {
            Title = "Notes", Kind = WayfinderEntryKind.Waypoint, Category = "工作",
            Keywords = new() { "project A", "Project" }, TargetPath = @"C:\Users\Developer"
        };
        Assert.Equal(440, WayfinderScoring.Score(item, " project "));
        Assert.Equal(390, WayfinderScoring.Score(item, "  noTES  工作  project  developer "));
        Assert.Equal(0, WayfinderScoring.Score(item, "notes missing"));
        Assert.Equal(150, WayfinderScoring.Score(item, " \t "));
    }

    [Theory]
    [InlineData("", 20)]
    [InlineData("word", 50)]
    [InlineData("word tag", 7)]
    [InlineData("word", 0)]
    [InlineData("absent", 50)]
    [InlineData("   ", int.MaxValue)]
    public async Task Search_ReturnsStableTopMatchesAndIndependentCopies(string query, int limit)
    {
        using var tmp = new TempDir();
        var logger = Serilog.Log.Logger;
        var bus = new InProcessEventBus(logger);
        var config = new WorkspaceConfigService(tmp.Path, bus, logger);
        var service = new WayfinderService(tmp.Path, tmp.Path, config, bus, logger);
        var entries = Enumerable.Range(0, 500).Select(i => new WayfinderEntry
        {
            Id = i.ToString(),
            Title = (i % 2 == 0 ? "word" : "Word") + (i * 31 % 23),
            Kind = i % 5 == 0 ? WayfinderEntryKind.Folder : WayfinderEntryKind.File,
            Keywords = i % 3 == 0 ? new() { "tag" } : new() { "word" }
        }).ToList();
        service.RegisterSource(new TestSource("first", entries.Take(250).ToArray()));
        service.RegisterSource(new TestSource("second", entries.Skip(250).ToArray()));
        await service.RefreshSnapshotFromSourcesAsync();

        var expected = entries.Where(e => e.Kind == WayfinderEntryKind.File)
            .Select(e => (e.Id, Score: WayfinderScoring.Score(e, query), e.Title))
            .Where(e => e.Score > 0)
            .OrderByDescending(e => e.Score).ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(1, limit)).Select(e => (e.Id, e.Score)).ToArray();

        var actual = service.Search(query, WayfinderEntryKind.File, limit);
        Assert.Equal(expected, actual.Select(e => (e.Id, e.Score)).ToArray());
        if (actual.Count == 0) return;
        actual[0].Title = "changed";
        actual[0].Keywords.Clear();
        var repeated = service.Search(query, WayfinderEntryKind.File, limit);
        Assert.NotEqual("changed", repeated[0].Title);
        Assert.NotEmpty(repeated[0].Keywords);
    }

    [Fact]
    public async Task EmptySearch_DoesNotTriggerRecursiveUpdates_AndCancelledRefreshKeepsSnapshot()
    {
        using var tmp = new TempDir();
        var logger = Serilog.Log.Logger;
        var bus = new InProcessEventBus(logger);
        var config = new WorkspaceConfigService(tmp.Path, bus, logger);
        var service = new WayfinderService(tmp.Path, tmp.Path, config, bus, logger);
        var updates = 0;
        using var listener = bus.Subscribe<WayfinderIndexUpdatedEvent>(_ => updates++);
        Assert.Empty(service.Search(""));
        Assert.Equal(0, updates);
        service.RegisterSource(new TestSource("test", new[] { new WayfinderEntry { Title = "one" } }));
        await service.RefreshSnapshotFromSourcesAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RebuildIndexAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RefreshSnapshotFromSourcesAsync(cts.Token));
        Assert.False(service.Status.IsIndexing);
        Assert.Single(service.Search("one"));
        Assert.Equal(1, updates);
    }

    private sealed class TestSource(string id, IReadOnlyList<WayfinderEntry> entries) : IWayfinderSource
    {
        public string SourceId => id;
        public string DisplayName => id;
        public Task<IReadOnlyList<WayfinderEntry>> GetEntriesAsync(CancellationToken ct = default) => Task.FromResult(entries);
        public bool CanExecute(WayfinderEntry entry) => false;
        public Task<bool> ExecuteAsync(WayfinderEntry entry, CancellationToken ct = default) => Task.FromResult(false);
    }

    [Fact]
    public async Task LocalFileIndexSource_RespectsDepthAndExcludes()
    {
        using var tmp = new TempDir();
        var dataDir = Path.Combine(tmp.Path, "data");
        var rootDir = Path.Combine(tmp.Path, "scan");
        Directory.CreateDirectory(rootDir);
        Directory.CreateDirectory(Path.Combine(rootDir, "node_modules"));
        Directory.CreateDirectory(Path.Combine(rootDir, "docs", "deep", "too-deep"));

        await File.WriteAllTextAsync(Path.Combine(rootDir, "readme.md"), "hello");
        await File.WriteAllTextAsync(Path.Combine(rootDir, "node_modules", "ignored.js"), "ignored");
        await File.WriteAllTextAsync(Path.Combine(rootDir, "docs", "guide.md"), "guide");
        await File.WriteAllTextAsync(Path.Combine(rootDir, "docs", "deep", "too-deep", "hidden.md"), "hidden");

        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(dataDir, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();
        await cfg.UpdateAsync(c =>
        {
            c.WayfinderRoots = new List<WayfinderIndexRoot>
            {
                new() { Id = "test", DisplayName = "测试目录", RootPath = rootDir, MaxDepth = 1, Enabled = true }
            };
        });

        var source = new LocalFileIndexSource(dataDir, cfg, diag.CreateZoneLogger("Wayfinder"));
        await source.RebuildAsync();
        var entries = await source.GetEntriesAsync();

        Assert.Contains(entries, e => e.Title == "readme.md");
        Assert.Contains(entries, e => e.Title == "guide.md");
        Assert.DoesNotContain(entries, e => e.Title == "ignored.js");
        Assert.DoesNotContain(entries, e => e.Title == "hidden.md");
    }

    [Fact]
    public async Task RebuildingUnchangedFiles_KeepsCacheAndWritesChanges()
    {
        using var tmp = new TempDir();
        var rootDir = Directory.CreateDirectory(Path.Combine(tmp.Path, "scan")).FullName;
        var file = Path.Combine(rootDir, "readme.md");
        await File.WriteAllTextAsync(file, "hello");
        File.SetLastWriteTimeUtc(file, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var logger = Serilog.Log.Logger;
        var cfg = new WorkspaceConfigService(tmp.Path, new InProcessEventBus(logger), logger);
        await cfg.UpdateAsync(c => c.WayfinderRoots = new() { new() { RootPath = rootDir } });
        var source = new LocalFileIndexSource(tmp.Path, cfg, logger);
        Assert.Equal(1, await source.RebuildAsync());

        var cachePath = Path.Combine(tmp.Path, "wayfinder-index.json");
        File.SetLastWriteTimeUtc(cachePath, DateTime.UtcNow.AddDays(-1));
        var previousWrite = File.GetLastWriteTimeUtc(cachePath);
        var reloaded = new LocalFileIndexSource(tmp.Path, cfg, logger);
        await reloaded.LoadCacheAsync();
        await reloaded.RebuildAsync();
        Assert.Equal(previousWrite, File.GetLastWriteTimeUtc(cachePath));

        await File.WriteAllTextAsync(file, "content changed");
        File.SetLastWriteTimeUtc(file, new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await reloaded.RebuildAsync();
        Assert.NotEqual(previousWrite, File.GetLastWriteTimeUtc(cachePath));
    }

    [Fact]
    public async Task WayfinderService_AggregatesCustomWaypointsAndFiltersByKind()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();

        var service = new WayfinderService(tmp.Path, Path.Combine(tmp.Path, "logs"), cfg, bus, diag.CreateZoneLogger("Wayfinder"));
        await service.InitializeAsync();

        await service.AddCustomWaypointAsync("我的项目入口", tmp.Path, "开发", "工作区根目录", new[] { "proj", "code" });
        var hits = service.Search("proj", WayfinderEntryKind.Waypoint);

        Assert.Single(hits);
        Assert.Equal("我的项目入口", hits[0].Title);
    }
}
