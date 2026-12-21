using System.Runtime.InteropServices;
using System.Text;
using CompassDesk.Contracts;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace CompassDesk.Diagnostics;

/// <summary>
/// 基于开源日志框架 Serilog 的统一日志与诊断排查服务。
/// 同时输出滚动文本日志(.log)、结构化 JSON 日志(.clef)、调试窗口及内存实时查看器。
/// </summary>
public sealed class DiagnosticsService : IDiagnosticsService, IDisposable
{
    private const string FileOutputTemplate =
        "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff} {Level:u3}] [T{ThreadId}] [{Zone}] {Message:lj}{NewLine}{Exception}";

    private readonly LoggingLevelSwitch _levelSwitch;
    private readonly InMemoryLogSink _memorySink;
    private readonly Logger _rootLogger;
    private readonly bool _setAsGlobalLogger;
    private bool _disposed;

    public string LogDirectory { get; }

    public event Action<LogEntry>? LogReceived
    {
        add => _memorySink.LogReceived += value;
        remove => _memorySink.LogReceived -= value;
    }

    public DiagnosticsService(
        string logDirectory,
        string minimumLevel = "Information",
        bool setAsGlobalLogger = false,
        int memoryCapacity = 2000)
    {
        LogDirectory = Path.GetFullPath(logDirectory);
        Directory.CreateDirectory(LogDirectory);

        _setAsGlobalLogger = setAsGlobalLogger;
        _memorySink = new InMemoryLogSink(memoryCapacity);
        _levelSwitch = new LoggingLevelSwitch(ParseLevel(minimumLevel));

        var textLogPath = Path.Combine(LogDirectory, "compassdesk-.log");
        var clefLogPath = Path.Combine(LogDirectory, "compassdesk-.clef");

        _rootLogger = new LoggerConfiguration()
            .MinimumLevel.ControlledBy(_levelSwitch)
            .Enrich.WithProperty("AppProduct", AppMetadata.ProductName)
            .Enrich.WithProperty("AppVersion", AppMetadata.DisplayVersion)
            .Enrich.WithThreadId()
            .WriteTo.File(
                path: textLogPath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 14,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: true,
                encoding: Encoding.UTF8,
                outputTemplate: FileOutputTemplate)
            .WriteTo.File(
                formatter: new CompactJsonFormatter(),
                path: clefLogPath,
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                fileSizeLimitBytes: 10 * 1024 * 1024,
                rollOnFileSizeLimit: true,
                shared: true,
                encoding: Encoding.UTF8)
            .WriteTo.Debug(outputTemplate: FileOutputTemplate)
            .WriteTo.Sink(_memorySink)
            .CreateLogger();

        if (_setAsGlobalLogger)
        {
            Log.Logger = _rootLogger;
        }

        CreateZoneLogger("Diagnostics").Information(
            "Serilog 日志系统已启动 | 产品={Product} 版本={Version} 日志级别={Level} 目录={LogDirectory}",
            AppMetadata.ProductName,
            AppMetadata.DisplayVersion,
            GetMinimumLevel(),
            LogDirectory);
    }

    public ILogger CreateZoneLogger(string zoneName)
    {
        return _rootLogger
            .ForContext("Zone", string.IsNullOrWhiteSpace(zoneName) ? "Host" : zoneName);
    }

    public ILogger CreatePluginLogger(string pluginId)
    {
        var safeId = string.IsNullOrWhiteSpace(pluginId) ? "unknown" : pluginId;
        return _rootLogger
            .ForContext("Zone", $"Plugin:{safeId}")
            .ForContext("PluginId", safeId);
    }

    public string GetMinimumLevel() => _levelSwitch.MinimumLevel.ToString();

    public void SetMinimumLevel(string levelName)
    {
        var parsed = ParseLevel(levelName);
        var previous = _levelSwitch.MinimumLevel;
        _levelSwitch.MinimumLevel = parsed;
        CreateZoneLogger("Diagnostics").Information(
            "运行期日志级别已动态切换: {Previous} -> {Current}",
            previous,
            parsed);
    }

    public IReadOnlyList<LogEntry> GetRecentLogs(
        string? levelFilter = null,
        string? zoneFilter = null,
        string? searchKeyword = null,
        int maxCount = 500)
    {
        IEnumerable<LogEntry> query = _memorySink.Snapshot();

        if (!string.IsNullOrWhiteSpace(levelFilter) &&
            !string.Equals(levelFilter, "All", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(levelFilter, "全部", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(e => string.Equals(e.Level, levelFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(zoneFilter) &&
            !string.Equals(zoneFilter, "All", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(zoneFilter, "全部", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(e => e.Zone.Contains(zoneFilter, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(searchKeyword))
        {
            var kw = searchKeyword.Trim();
            query = query.Where(e =>
                e.Message.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                e.Zone.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
                (e.Exception?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false));
        }

        return query
            .TakeLast(Math.Max(1, maxCount))
            .Reverse()
            .ToList();
    }

    public void ClearInMemoryLogs()
    {
        _memorySink.Clear();
    }

    public async Task ExportDiagnosticsReportAsync(
        string destinationPath,
        string? extraSummary = null,
        CancellationToken ct = default)
    {
        var fullDest = Path.GetFullPath(destinationPath);
        var dir = Path.GetDirectoryName(fullDest);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var sb = new StringBuilder();
        sb.AppendLine("==========================================================");
        sb.AppendLine($"  {AppMetadata.ProductName} {AppMetadata.DisplayVersion} 诊断排查报告");
        sb.AppendLine("==========================================================");
        sb.AppendLine($"导出时间: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"操作系统: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($".NET 运行时: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"机器名称: {Environment.MachineName}");
        sb.AppendLine($"进程 ID: {Environment.ProcessId}");
        sb.AppendLine($"工作目录: {Environment.CurrentDirectory}");
        sb.AppendLine($"日志目录: {LogDirectory}");
        sb.AppendLine($"当前最小日志级别: {GetMinimumLevel()}");
        sb.AppendLine();

        if (!string.IsNullOrWhiteSpace(extraSummary))
        {
            sb.AppendLine("--- 运行时摘要 ---");
            sb.AppendLine(extraSummary.Trim());
            sb.AppendLine();
        }

        sb.AppendLine("--- 日志目录文件清单 ---");
        if (Directory.Exists(LogDirectory))
        {
            foreach (var file in Directory.GetFiles(LogDirectory).OrderByDescending(File.GetLastWriteTimeUtc))
            {
                var info = new FileInfo(file);
                sb.AppendLine($"  {info.Name}  ({info.Length:N0} bytes, {info.LastWriteTime:yyyy-MM-dd HH:mm:ss})");
            }
        }
        sb.AppendLine();

        sb.AppendLine("--- 最近内存日志（最多 500 条，倒序） ---");
        var recent = _memorySink.Snapshot().TakeLast(500).Reverse().ToList();
        foreach (var entry in recent)
        {
            sb.AppendLine($"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff} {entry.Level}] [T{entry.ThreadId}] [{entry.Zone}] {entry.Message}");
            if (!string.IsNullOrWhiteSpace(entry.Exception))
            {
                sb.AppendLine(entry.Exception);
            }
        }

        await File.WriteAllTextAsync(fullDest, sb.ToString(), Encoding.UTF8, ct).ConfigureAwait(false);
        CreateZoneLogger("Diagnostics").Information("已导出诊断排查报告: {Path} (包含 {Count} 条内存日志)", fullDest, recent.Count);
    }

    public void FlushAndClose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CreateZoneLogger("Diagnostics").Information("Serilog 日志系统正在刷盘并关闭。");
        _rootLogger.Dispose();
        if (_setAsGlobalLogger)
        {
            Log.CloseAndFlush();
        }
    }

    public void Dispose()
    {
        FlushAndClose();
    }

    public static LogEventLevel ParseLevel(string? levelName)
    {
        if (string.IsNullOrWhiteSpace(levelName))
        {
            return LogEventLevel.Information;
        }

        return Enum.TryParse<LogEventLevel>(levelName.Trim(), ignoreCase: true, out var level)
            ? level
            : LogEventLevel.Information;
    }
}
