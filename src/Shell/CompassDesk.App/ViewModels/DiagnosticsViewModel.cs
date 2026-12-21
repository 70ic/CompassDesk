using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class DiagnosticsViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;

    private string _selectedMinLevel = "Information";
    private string _levelFilter = "全部";
    private string _zoneFilter = "全部";
    private string _searchKeyword = string.Empty;
    private string _statusMessage = string.Empty;
    private int _visibleCount;

    public ObservableCollection<LogEntry> Logs { get; } = new();
    public IReadOnlyList<string> MinLevelOptions { get; } = new[] { "Verbose", "Debug", "Information", "Warning", "Error", "Fatal" };
    public IReadOnlyList<string> LevelFilterOptions { get; } = new[] { "全部", "Verbose", "Debug", "Information", "Warning", "Error", "Fatal" };
    public ObservableCollection<string> ZoneFilterOptions { get; } = new() { "全部", "Host", "Diagnostics", "Config", "Zones", "Reminders", "Focus", "Wayfinder", "Plugins", "Plugin:" };

    public string LogDirectory => _host.LogDirectory;
    public int VisibleCount { get => _visibleCount; set => SetProperty(ref _visibleCount, value); }
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }

    public string SelectedMinLevel
    {
        get => _selectedMinLevel;
        set
        {
            if (SetProperty(ref _selectedMinLevel, value))
            {
                _host.Diagnostics.SetMinimumLevel(value);
                _ = _host.ConfigService.UpdateAsync(cfg => cfg.MinimumLogLevel = value);
                StatusMessage = $"已将 Serilog 最小日志级别切换为 {value}。";
            }
        }
    }

    public string LevelFilter
    {
        get => _levelFilter;
        set
        {
            if (SetProperty(ref _levelFilter, value))
            {
                RefreshLogs();
            }
        }
    }

    public string ZoneFilter
    {
        get => _zoneFilter;
        set
        {
            if (SetProperty(ref _zoneFilter, value))
            {
                RefreshLogs();
            }
        }
    }

    public string SearchKeyword
    {
        get => _searchKeyword;
        set
        {
            if (SetProperty(ref _searchKeyword, value))
            {
                RefreshLogs();
            }
        }
    }

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ClearViewCommand { get; }
    public RelayCommand OpenLogFolderCommand { get; }
    public AsyncRelayCommand ExportReportCommand { get; }
    public RelayCommand EmitTestLogsCommand { get; }

    public DiagnosticsViewModel(WorkspaceHost host)
    {
        _host = host;
        _selectedMinLevel = _host.Diagnostics.GetMinimumLevel();

        RefreshCommand = new RelayCommand(RefreshLogs);
        ClearViewCommand = new RelayCommand(() =>
        {
            _host.Diagnostics.ClearInMemoryLogs();
            RefreshLogs();
            StatusMessage = "已清空内存日志视图（磁盘 .log 与 .clef 文件保留不变）。";
        });

        OpenLogFolderCommand = new RelayCommand(() =>
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_host.LogDirectory}\"") { UseShellExecute = true });
        });

        ExportReportCommand = new AsyncRelayCommand(async () =>
        {
            var fileName = $"compassdesk-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
            var destPath = Path.Combine(_host.LogDirectory, fileName);
            await _host.Diagnostics.ExportDiagnosticsReportAsync(destPath, _host.BuildRuntimeSummary());
            StatusMessage = $"已导出诊断排查报告：{fileName}";
        });

        EmitTestLogsCommand = new RelayCommand(() =>
        {
            var logger = _host.Diagnostics.CreateZoneLogger("Diagnostics");
            logger.Debug("诊断自检 Debug 日志（将最小级别设为 Debug 或 Verbose 可见）。");
            logger.Information("诊断自检 Information 日志：Serilog 管道工作正常。");
            logger.Warning("诊断自检 Warning 日志：这是一条模拟警告消息。");
            StatusMessage = "已写入 Debug / Information / Warning 自检日志。";
            RefreshLogs();
        });

        RefreshLogs();
    }

    public void RefreshLogs()
    {
        var items = _host.Diagnostics.GetRecentLogs(LevelFilter, ZoneFilter, SearchKeyword, maxCount: 400);
        Logs.Clear();
        foreach (var entry in items)
        {
            Logs.Add(entry);
        }
        VisibleCount = Logs.Count;
    }

    public void OnLogReceived(LogEntry entry)
    {
        if (LevelFilter != "全部" && !string.Equals(entry.Level, LevelFilter, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (ZoneFilter != "全部" && !entry.Zone.Contains(ZoneFilter, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (!string.IsNullOrWhiteSpace(SearchKeyword) &&
            !entry.Message.Contains(SearchKeyword, StringComparison.OrdinalIgnoreCase) &&
            !entry.Zone.Contains(SearchKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Logs.Insert(0, entry);
        while (Logs.Count > 400)
        {
            Logs.RemoveAt(Logs.Count - 1);
        }
        VisibleCount = Logs.Count;
    }
}
