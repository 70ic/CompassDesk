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
        Assert.Contains("›", crumb);
        Assert.Contains("CompassDesk", crumb);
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
