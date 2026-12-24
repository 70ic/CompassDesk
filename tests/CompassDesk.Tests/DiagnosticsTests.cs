using CompassDesk.Diagnostics;
using Xunit;

namespace CompassDesk.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CompassDeskTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
        catch
        {
            // 忽略测试清理瞬时文件锁
        }
    }
}

public sealed class DiagnosticsTests
{
    [Fact]
    public async Task Serilog_WritesLogAndClefFiles_AndCapturesStructuredProperties()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(tmp.Path, minimumLevel: "Information", setAsGlobalLogger: false);

        var zoneLogger = diag.CreateZoneLogger("Reminders");
        zoneLogger.Information("测试提醒分区日志");

        var pluginLogger = diag.CreatePluginLogger("compassdesk.plugin.demo");
        pluginLogger.Warning("测试插件警告日志");

        var entries = diag.GetRecentLogs();
        Assert.Contains(entries, e => e.Zone == "Reminders" && e.Message.Contains("测试提醒分区日志"));
        Assert.Contains(entries, e => e.PluginId == "compassdesk.plugin.demo" && e.Level == "Warning");

        var reportPath = Path.Combine(tmp.Path, "report.txt");
        await diag.ExportDiagnosticsReportAsync(reportPath, "unit-test-summary");
        Assert.True(File.Exists(reportPath));
        var reportText = await File.ReadAllTextAsync(reportPath);
        Assert.Contains("rc0.1.0", reportText);
        Assert.Contains("unit-test-summary", reportText);

        diag.FlushAndClose();

        Assert.NotEmpty(Directory.GetFiles(tmp.Path, "compassdesk-*.log"));
        Assert.NotEmpty(Directory.GetFiles(tmp.Path, "compassdesk-*.clef"));
    }

    [Fact]
    public void SetMinimumLevel_DynamicallyControlsOutput()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(tmp.Path, minimumLevel: "Information", setAsGlobalLogger: false);
        var logger = diag.CreateZoneLogger("TestZone");

        logger.Debug("hidden-debug-1");
        Assert.DoesNotContain(diag.GetRecentLogs(), e => e.Message.Contains("hidden-debug-1"));

        diag.SetMinimumLevel("Debug");
        logger.Debug("visible-debug-2");
        Assert.Contains(diag.GetRecentLogs(), e => e.Message.Contains("visible-debug-2"));

        diag.SetMinimumLevel("Warning");
        logger.Information("hidden-info-3");
        Assert.DoesNotContain(diag.GetRecentLogs(), e => e.Message.Contains("hidden-info-3"));
    }

    [Fact]
    public void InMemoryLogSink_CircularBufferWrapsAround_AndQueriesNewestFirst()
    {
        var sink = new InMemoryLogSink(capacity: 100);
        for (int i = 0; i < 130; i++)
        {
            var evt = new Serilog.Events.LogEvent(
                DateTimeOffset.Now,
                i % 2 == 0 ? Serilog.Events.LogEventLevel.Information : Serilog.Events.LogEventLevel.Warning,
                null,
                Serilog.Events.MessageTemplate.Empty,
                new[] { new Serilog.Events.LogEventProperty("Zone", new Serilog.Events.ScalarValue($"Z{i}")) });
            sink.Emit(evt);
        }

        var snapshot = sink.Snapshot();
        Assert.Equal(100, snapshot.Count);
        Assert.Equal("Z30", snapshot[0].Zone);
        Assert.Equal("Z129", snapshot[^1].Zone);

        var recentWarnings = sink.QueryRecent("Warning", null, null, maxCount: 5);
        Assert.Equal(5, recentWarnings.Count);
        Assert.Equal("Z129", recentWarnings[0].Zone);
        Assert.Equal("Z121", recentWarnings[4].Zone);
    }
}
