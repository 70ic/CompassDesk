using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class DiagnosticsViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private bool _suppressSelectionEvents;

    private string _selectedMinLevel = "Information";
    private string _levelFilterValue = "ALL";
    private string _zoneFilterValue = "ALL";
    private LocalizedOption<string>? _selectedLevelFilter;
    private LocalizedOption<string>? _selectedZoneFilter;
    private string _searchKeyword = string.Empty;
    private string _statusMessage = string.Empty;
    private int _visibleCount;
    private string _visibleCountText = string.Empty;

    private static readonly string[] RawLevels = { "Verbose", "Debug", "Information", "Warning", "Error", "Fatal" };
    private static readonly string[] RawZones = { "Host", "Diagnostics", "Config", "Kernel", "Localization", "Reminders", "Focus", "Wayfinder", "Plugins", "Plugin:" };

    public BatchObservableCollection<LogEntry> Logs { get; } = new();
    public IReadOnlyList<string> MinLevelOptions { get; } = RawLevels;
    public ObservableCollection<LocalizedOption<string>> LevelFilterOptions { get; } = new();
    public ObservableCollection<LocalizedOption<string>> ZoneFilterOptions { get; } = new();

    public string LogDirectory => _host.LogDirectory;
    public int VisibleCount { get => _visibleCount; set { if (SetProperty(ref _visibleCount, value)) VisibleCountText = Loc.F("diagnostics.count", value); } }
    public string VisibleCountText { get => _visibleCountText; set => SetProperty(ref _visibleCountText, value); }
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }

    public string SelectedMinLevel
    {
        get => _selectedMinLevel;
        set
        {
            if (SetProperty(ref _selectedMinLevel, value))
            {
                _host.Diagnostics.SetMinimumLevel(value);
                _ = _host.ConfigService.UpdateAsync(cfg => cfg.MinimumLogLevel = value)
                    .ContinueWith(t => _host.HostLogger.Warning(t.Exception?.GetBaseException(), "保存日志级别配置失败。"), TaskContinuationOptions.OnlyOnFaulted);
                StatusMessage = Loc.F("diagnostics.msg.levelChanged", value);
            }
        }
    }

    public LocalizedOption<string>? SelectedLevelFilter
    {
        get => _selectedLevelFilter;
        set
        {
            if (SetProperty(ref _selectedLevelFilter, value) && value is not null && !_suppressSelectionEvents)
            {
                _levelFilterValue = value.Value;
                RefreshLogs();
            }
        }
    }

    public LocalizedOption<string>? SelectedZoneFilter
    {
        get => _selectedZoneFilter;
        set
        {
            if (SetProperty(ref _selectedZoneFilter, value) && value is not null && !_suppressSelectionEvents)
            {
                _zoneFilterValue = value.Value;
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
            StatusMessage = Loc.T("diagnostics.msg.cleared");
        });

        OpenLogFolderCommand = new RelayCommand(() =>
        {
            try
            {
                Directory.CreateDirectory(_host.LogDirectory);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_host.LogDirectory}\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _host.HostLogger.Warning(ex, "打开日志目录失败: {Path}", _host.LogDirectory);
                StatusMessage = ex.Message;
            }
        });

        ExportReportCommand = new AsyncRelayCommand(async () =>
        {
            var fileName = $"compassdesk-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt";
            var destPath = Path.Combine(_host.LogDirectory, fileName);
            await _host.Diagnostics.ExportDiagnosticsReportAsync(destPath, _host.BuildRuntimeSummary());
            StatusMessage = Loc.F("diagnostics.msg.exported", fileName);
        });

        EmitTestLogsCommand = new RelayCommand(() =>
        {
            var logger = _host.Diagnostics.CreateZoneLogger("Diagnostics");
            logger.Debug("诊断自检 Debug 日志（将最小级别设为 Debug 或 Verbose 可见）。");
            logger.Information("诊断自检 Information 日志：Serilog 管道工作正常。");
            logger.Warning("诊断自检 Warning 日志：这是一条模拟警告消息。");
            StatusMessage = Loc.T("diagnostics.msg.testWritten");
            RefreshLogs();
        });

        RebuildFilterOptions();
    }

    public void RefreshLanguage()
    {
        RebuildFilterOptions();
        VisibleCountText = Loc.F("diagnostics.count", VisibleCount);
    }

    private void RebuildFilterOptions()
    {
        _suppressSelectionEvents = true;
        try
        {
            var allLabel = Loc.T("common.all");
            LevelFilterOptions.Clear();
            LevelFilterOptions.Add(new LocalizedOption<string>("ALL", allLabel));
            foreach (var lvl in RawLevels)
            {
                LevelFilterOptions.Add(new LocalizedOption<string>(lvl, lvl));
            }
            _selectedLevelFilter = LevelFilterOptions.FirstOrDefault(o => o.Value == _levelFilterValue) ?? LevelFilterOptions[0];
            OnPropertyChanged(nameof(SelectedLevelFilter));

            ZoneFilterOptions.Clear();
            ZoneFilterOptions.Add(new LocalizedOption<string>("ALL", allLabel));
            foreach (var z in RawZones)
            {
                ZoneFilterOptions.Add(new LocalizedOption<string>(z, z));
            }
            _selectedZoneFilter = ZoneFilterOptions.FirstOrDefault(o => o.Value == _zoneFilterValue) ?? ZoneFilterOptions[0];
            OnPropertyChanged(nameof(SelectedZoneFilter));
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    public void RefreshLogs()
    {
        var levelParam = _levelFilterValue == "ALL" ? null : _levelFilterValue;
        var zoneParam = _zoneFilterValue == "ALL" ? null : _zoneFilterValue;
        var items = _host.Diagnostics.GetRecentLogs(levelParam, zoneParam, SearchKeyword, maxCount: 400);
        Logs.ReplaceAll(items);
        VisibleCount = Logs.Count;
        VisibleCountText = Loc.F("diagnostics.count", VisibleCount);
    }

    public void OnLogReceived(LogEntry entry) => OnLogsReceivedBatch(new[] { entry });

    public void OnLogsReceivedBatch(IReadOnlyList<LogEntry> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        const int maxVisible = 400;
        var hasLevel = _levelFilterValue != "ALL";
        var hasZone = _zoneFilterValue != "ALL";
        var hasKeyword = !string.IsNullOrWhiteSpace(SearchKeyword);
        var keyword = hasKeyword ? SearchKeyword.Trim() : null;

        List<LogEntry>? matching = null;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var entry = entries[i];
            if (hasLevel && !string.Equals(entry.Level, _levelFilterValue, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (hasZone && !entry.Zone.Contains(_zoneFilterValue, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (keyword is not null &&
                !entry.Message.Contains(keyword, StringComparison.OrdinalIgnoreCase) &&
                !entry.Zone.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            (matching ??= new List<LogEntry>(Math.Min(entries.Count, maxVisible))).Add(entry);
            if (matching.Count >= maxVisible)
            {
                break;
            }
        }

        if (matching is null || matching.Count == 0)
        {
            return;
        }

        if (matching.Count < maxVisible && Logs.Count > 0)
        {
            var keep = Math.Min(Logs.Count, maxVisible - matching.Count);
            for (int i = 0; i < keep; i++)
            {
                matching.Add(Logs[i]);
            }
        }

        Logs.ReplaceAll(matching);
        VisibleCount = Logs.Count;
    }
}
