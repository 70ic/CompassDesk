using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using CompassDesk.Contracts.Storage;
using Serilog;

namespace CompassDesk.Module.Focus;

public sealed class FocusService : IFocusService, IWayfinderSource, IDisposable
{
    private readonly string _historyPath;
    private readonly IWorkspaceConfigService _configService;
    private readonly IEventBus _eventBus;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly object _tickerLock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);

    private FocusPreset _activePreset;
    private FocusPreset _presetSnapshot;
    private FocusPhase _phase = FocusPhase.Idle;
    private FocusPhase _phaseBeforePause = FocusPhase.Idle;
    private TimeSpan _totalDuration = TimeSpan.FromMinutes(25);
    private TimeSpan _remaining = TimeSpan.FromMinutes(25);
    private string? _linkedTaskTitle;
    private string? _linkedReminderId;
    private int _completedCycles;
    private DateTimeOffset? _currentSessionStartedAt;
    private List<FocusSessionRecord> _history = new();

    private CancellationTokenSource? _timerCts;
    private Task? _timerTask;

    public string SourceId => "module.focus";
    public string DisplayName => "专注模式命令";
    public bool IsTickerRunning
    {
        get
        {
            lock (_tickerLock)
            {
                return _timerTask is { IsCompleted: false };
            }
        }
    }

    public FocusSnapshot CurrentSnapshot
    {
        get
        {
            lock (_lock)
            {
                return BuildSnapshotUnsafe();
            }
        }
    }

    public bool IsDndActive
    {
        get
        {
            lock (_lock)
            {
                return _phase == FocusPhase.Focusing && _activePreset.SuppressReminderPopups;
            }
        }
    }

    public FocusService(
        string dataDirectory,
        IWorkspaceConfigService configService,
        IEventBus eventBus,
        ILogger logger)
    {
        Directory.CreateDirectory(dataDirectory);
        _historyPath = Path.Combine(dataDirectory, "focus-history.json");
        _configService = configService;
        _eventBus = eventBus;
        _logger = logger;

        var presets = GetPresets();
        var activeId = configService.Current.ActiveFocusPresetId;
        _activePreset = presets.FirstOrDefault(p => string.Equals(p.Id, activeId, StringComparison.OrdinalIgnoreCase))?.Clone()
                        ?? presets.First().Clone();
        _presetSnapshot = _activePreset.Clone();
        _totalDuration = TimeSpan.FromMinutes(Math.Max(1, _activePreset.FocusMinutes));
        _remaining = _totalDuration;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        try
        {
            var loaded = await JsonFileStore.LoadAsync<List<FocusSessionRecord>>(_historyPath, ct).ConfigureAwait(false);
            lock (_lock)
            {
                loaded?.RemoveAll(item => item is null);
                _history = loaded ?? new List<FocusSessionRecord>();
            }
            _logger.Information("已加载 {Count} 条历史专注记录，今日累计专注 {Minutes} 分钟。",
                _history.Count, GetTodayTotalMinutes());
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Error(ex, "读取专注历史记录失败: {Path}", _historyPath);
            lock (_lock)
            {
                _history = new List<FocusSessionRecord>();
            }
        }
    }

    public IReadOnlyList<FocusPreset> GetPresets()
    {
        var presets = _configService.Current.FocusPresets;
        if (presets.Count > 0)
        {
            return presets;
        }

        return new List<FocusPreset>
        {
            new() { Id = "preset.pomodoro", Name = "经典番茄 (25/5)", FocusMinutes = 25, ShortBreakMinutes = 5, LongBreakMinutes = 15, CyclesBeforeLongBreak = 4, SuppressReminderPopups = true }
        };
    }

    public void SelectPreset(string presetId)
    {
        var preset = GetPresets().FirstOrDefault(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
        if (preset is null)
        {
            return;
        }

        FocusSnapshot snapshot;
        lock (_lock)
        {
            _activePreset = preset.Clone();
            _presetSnapshot = _activePreset.Clone();
            if (_phase == FocusPhase.Idle)
            {
                _totalDuration = TimeSpan.FromMinutes(Math.Max(1, _activePreset.FocusMinutes));
                _remaining = _totalDuration;
            }
            snapshot = BuildSnapshotUnsafe();
        }

        _ = _configService.UpdateAsync(cfg => cfg.ActiveFocusPresetId = preset.Id)
            .ContinueWith(t => _logger.Warning(t.Exception?.GetBaseException(), "保存专注预设配置失败。"), TaskContinuationOptions.OnlyOnFaulted);
        _logger.Information("切换专注预设: {Preset} ({Focus}/{Break} 分钟)",
            preset.Name, preset.FocusMinutes, preset.ShortBreakMinutes);
        _eventBus.Publish(new FocusStateChangedEvent(snapshot));
    }

    public void StartCustomFocus(
        int focusMinutes,
        int breakMinutes,
        string? taskTitle = null,
        string? linkedReminderId = null,
        bool suppressPopups = true)
    {
        focusMinutes = Math.Clamp(focusMinutes, 1, 240);
        breakMinutes = Math.Clamp(breakMinutes, 1, 60);

        lock (_lock)
        {
            _activePreset = new FocusPreset
            {
                Id = "preset.custom",
                Name = $"自定义专注 ({focusMinutes}/{breakMinutes})",
                FocusMinutes = focusMinutes,
                ShortBreakMinutes = breakMinutes,
                LongBreakMinutes = Math.Max(breakMinutes, 10),
                CyclesBeforeLongBreak = 4,
                SuppressReminderPopups = suppressPopups
            };
            _presetSnapshot = _activePreset.Clone();
        }

        Start(taskTitle, linkedReminderId);
    }

    public void Start(string? taskTitle = null, string? linkedReminderId = null)
    {
        FocusSnapshot snapshot;
        lock (_lock)
        {
            _phase = FocusPhase.Focusing;
            _phaseBeforePause = FocusPhase.Focusing;
            _totalDuration = TimeSpan.FromMinutes(Math.Max(1, _activePreset.FocusMinutes));
            _remaining = _totalDuration;
            _linkedTaskTitle = string.IsNullOrWhiteSpace(taskTitle) ? null : taskTitle.Trim();
            _linkedReminderId = linkedReminderId;
            _currentSessionStartedAt = DateTimeOffset.Now;
            snapshot = BuildSnapshotUnsafe();
        }

        _logger.Information("开始专注模式: {Preset} | 时长={Minutes}m | 免打扰={Dnd} | 关联任务={Task}",
            snapshot.ActivePreset.Name, snapshot.ActivePreset.FocusMinutes,
            snapshot.SuppressReminderPopups, snapshot.LinkedTaskTitle ?? "(无)");
        _eventBus.Publish(new FocusStateChangedEvent(snapshot));
    }

    public void Pause()
    {
        FocusSnapshot? snapshot = null;
        lock (_lock)
        {
            if (_phase is FocusPhase.Focusing or FocusPhase.ShortBreak or FocusPhase.LongBreak)
            {
                _phaseBeforePause = _phase;
                _phase = FocusPhase.Paused;
                snapshot = BuildSnapshotUnsafe();
            }
        }

        if (snapshot is not null)
        {
            _logger.Information("专注计时已暂停，剩余 {Remaining:mm\\:ss}", snapshot.Remaining);
            _eventBus.Publish(new FocusStateChangedEvent(snapshot));
        }
    }

    public void Resume()
    {
        FocusSnapshot? snapshot = null;
        lock (_lock)
        {
            if (_phase == FocusPhase.Paused)
            {
                _phase = _phaseBeforePause == FocusPhase.Idle ? FocusPhase.Focusing : _phaseBeforePause;
                snapshot = BuildSnapshotUnsafe();
            }
        }

        if (snapshot is not null)
        {
            _logger.Information("专注计时已恢复: 阶段={Phase} 剩余={Remaining:mm\\:ss}", snapshot.Phase, snapshot.Remaining);
            _eventBus.Publish(new FocusStateChangedEvent(snapshot));
        }
    }

    public void Reset()
    {
        FocusSnapshot snapshot;
        lock (_lock)
        {
            _phase = FocusPhase.Idle;
            _phaseBeforePause = FocusPhase.Idle;
            _totalDuration = TimeSpan.FromMinutes(Math.Max(1, _activePreset.FocusMinutes));
            _remaining = _totalDuration;
            _currentSessionStartedAt = null;
            snapshot = BuildSnapshotUnsafe();
        }

        _logger.Information("专注计时器已重置。");
        _eventBus.Publish(new FocusStateChangedEvent(snapshot));
    }

    public async Task SkipPhaseAsync(CancellationToken ct = default)
    {
        FocusSessionRecord? record;
        FocusSnapshot snapshot;
        lock (_lock)
        {
            CompleteCurrentPhaseLocked(completedNormally: false, out record, out snapshot);
        }

        await PublishPhaseCompletionAsync(record, snapshot, ct).ConfigureAwait(false);
    }

    public async Task AdvanceTickAsync(TimeSpan elapsed, CancellationToken ct = default)
    {
        FocusSessionRecord? record = null;
        FocusSnapshot? snapshot = null;
        bool completed = false;

        lock (_lock)
        {
            if (_phase is not (FocusPhase.Focusing or FocusPhase.ShortBreak or FocusPhase.LongBreak))
            {
                return;
            }

            _remaining -= elapsed;
            if (_remaining <= TimeSpan.Zero)
            {
                _remaining = TimeSpan.Zero;
                CompleteCurrentPhaseLocked(completedNormally: true, out record, out var nextSnap);
                snapshot = nextSnap;
                completed = true;
            }
            else
            {
                snapshot = BuildSnapshotUnsafe();
            }
        }

        if (completed)
        {
            await PublishPhaseCompletionAsync(record, snapshot, ct).ConfigureAwait(false);
        }
        else if (snapshot is not null)
        {
            _eventBus.Publish(new FocusStateChangedEvent(snapshot));
        }
    }

    public void StartTicker()
    {
        lock (_tickerLock)
        {
            if (_timerTask is { IsCompleted: false })
            {
                return;
            }

            var cts = new CancellationTokenSource();
            var ct = cts.Token;
            _timerCts = cts;
            _timerTask = Task.Run(async () =>
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                        {
                            break;
                        }
                        await AdvanceTickAsync(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, "专注计时器线程发生异常。");
                    }
                }
            }, ct);
        }
    }

    public void StopTicker()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_tickerLock)
        {
            cts = _timerCts;
            task = _timerTask;
            _timerCts = null;
            _timerTask = null;
        }

        if (cts is null)
        {
            return;
        }

        try { cts.Cancel(); } catch { /* 忽略 */ }
        var finished = true;
        if (task is not null)
        {
            try { finished = task.Wait(TimeSpan.FromSeconds(2)); } catch { /* 忽略 */ }
        }
        if (finished || task is null)
        {
            cts.Dispose();
        }
        else
        {
            _ = task.ContinueWith(_ => cts.Dispose(), TaskScheduler.Default);
        }
    }

    public IReadOnlyList<FocusSessionRecord> GetHistory()
    {
        lock (_lock)
        {
            return _history
                .OrderByDescending(r => r.EndedAt)
                .ToList();
        }
    }

    public int GetTodayTotalMinutes()
    {
        var today = DateTimeOffset.Now.Date;
        lock (_lock)
        {
            return _history
                .Where(r => r.EndedAt.Date == today)
                .Sum(r => r.ActualMinutes);
        }
    }

    public int GetTodaySessionCount()
    {
        var today = DateTimeOffset.Now.Date;
        lock (_lock)
        {
            return _history.Count(r => r.EndedAt.Date == today && r.Completed);
        }
    }

    public Task<IReadOnlyList<WayfinderEntry>> GetEntriesAsync(CancellationToken ct = default)
    {
        var entries = new List<WayfinderEntry>();
        foreach (var preset in GetPresets())
        {
            entries.Add(new WayfinderEntry
            {
                Id = $"focus:start:{preset.Id}",
                Title = $"启动专注: {preset.Name}",
                Subtitle = $"专注 {preset.FocusMinutes} 分钟 / 休息 {preset.ShortBreakMinutes} 分钟",
                TargetPath = $"compassdesk://zone/focus/start/{preset.Id}",
                Kind = WayfinderEntryKind.Command,
                Category = "专注命令",
                BreadcrumbGuide = $"专注模式 › 快速启动 › {preset.Name}",
                GuideNote = preset.SuppressReminderPopups ? "开启期间自动静默提醒弹窗" : "开启期间保持提醒弹窗",
                Keywords = new List<string> { "专注", "番茄", "focus", "pomodoro", preset.Name },
                SourceId = SourceId,
                SourceName = DisplayName,
                CustomActionId = preset.Id
            });
        }

        entries.Add(new WayfinderEntry
        {
            Id = "focus:toggle-pause",
            Title = CurrentSnapshot.Phase == FocusPhase.Paused ? "继续当前专注计时" : "暂停当前专注计时",
            Subtitle = $"当前阶段: {CurrentSnapshot.Phase}",
            TargetPath = "compassdesk://zone/focus/toggle-pause",
            Kind = WayfinderEntryKind.Command,
            Category = "专注命令",
            BreadcrumbGuide = "专注模式 › 控制 › 暂停/继续",
            GuideNote = "一键切换当前专注会话的暂停或继续状态",
            Keywords = new List<string> { "暂停", "继续", "focus", "pause", "resume" },
            SourceId = SourceId,
            SourceName = DisplayName,
            CustomActionId = "__toggle_pause__"
        });

        return Task.FromResult<IReadOnlyList<WayfinderEntry>>(entries);
    }

    public bool CanExecute(WayfinderEntry entry) => entry.Kind == WayfinderEntryKind.Command && entry.SourceId == SourceId;

    public Task<bool> ExecuteAsync(WayfinderEntry entry, CancellationToken ct = default)
    {
        if (entry.CustomActionId == "__toggle_pause__")
        {
            if (CurrentSnapshot.Phase == FocusPhase.Paused)
            {
                Resume();
            }
            else
            {
                Pause();
            }
            return Task.FromResult(true);
        }

        if (!string.IsNullOrWhiteSpace(entry.CustomActionId))
        {
            SelectPreset(entry.CustomActionId);
            Start($"从指路启动: {entry.Title}");
            return Task.FromResult(true);
        }

        return Task.FromResult(false);
    }

    public void Dispose()
    {
        StopTicker();
    }

    private void CompleteCurrentPhaseLocked(bool completedNormally, out FocusSessionRecord? record, out FocusSnapshot snapshot)
    {
        record = null;
        var effectivePhase = _phase == FocusPhase.Paused ? _phaseBeforePause : _phase;
        if (effectivePhase == FocusPhase.Focusing)
        {
            var startedAt = _currentSessionStartedAt ?? DateTimeOffset.Now;
            var endedAt = DateTimeOffset.Now;
            var plannedMinutes = Math.Max(1, _activePreset.FocusMinutes);
            var actualMinutes = completedNormally
                ? plannedMinutes
                : Math.Max(0, (int)Math.Round((_totalDuration - _remaining).TotalMinutes));

            record = new FocusSessionRecord
            {
                Id = Guid.NewGuid().ToString("N"),
                PresetName = _activePreset.Name,
                TaskTitle = _linkedTaskTitle ?? "未指定任务",
                StartedAt = startedAt,
                EndedAt = endedAt,
                PlannedMinutes = plannedMinutes,
                ActualMinutes = actualMinutes,
                Completed = completedNormally
            };
            _history.Add(record);

            if (completedNormally)
            {
                _completedCycles++;
            }

            var isLongBreak = _completedCycles > 0 && _completedCycles % Math.Max(1, _activePreset.CyclesBeforeLongBreak) == 0;
            _phase = isLongBreak ? FocusPhase.LongBreak : FocusPhase.ShortBreak;
            _phaseBeforePause = _phase;
            var breakMins = isLongBreak ? _activePreset.LongBreakMinutes : _activePreset.ShortBreakMinutes;
            _totalDuration = TimeSpan.FromMinutes(Math.Max(1, breakMins));
            _remaining = _totalDuration;
            _currentSessionStartedAt = null;
        }
        else
        {
            _phase = FocusPhase.Idle;
            _phaseBeforePause = FocusPhase.Idle;
            _totalDuration = TimeSpan.FromMinutes(Math.Max(1, _activePreset.FocusMinutes));
            _remaining = _totalDuration;
            _currentSessionStartedAt = null;
        }

        snapshot = BuildSnapshotUnsafe();
    }

    private async Task PublishPhaseCompletionAsync(FocusSessionRecord? record, FocusSnapshot snapshot, CancellationToken ct)
    {
        if (record is not null)
        {
            await SaveHistoryAsync(ct).ConfigureAwait(false);
            _logger.Information("专注阶段结束: 预设={Preset} | 完成={Completed} | 实际={Minutes}m | 切换至={NextPhase}",
                record.PresetName, record.Completed, record.ActualMinutes, snapshot.Phase);
            _eventBus.Publish(new FocusSessionCompletedEvent(record));
        }

        _eventBus.Publish(new FocusStateChangedEvent(snapshot));
    }

    private async Task SaveHistoryAsync(CancellationToken ct)
    {
        await _saveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<FocusSessionRecord> snapshot;
            lock (_lock)
            {
                snapshot = _history.ToList();
            }
            await JsonFileStore.SaveAsync(_historyPath, snapshot, ct).ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private FocusSnapshot BuildSnapshotUnsafe() => new()
    {
        Phase = _phase,
        IsPaused = _phase == FocusPhase.Paused,
        Remaining = _remaining,
        TotalDuration = _totalDuration,
        ActivePreset = _presetSnapshot,
        LinkedTaskTitle = _linkedTaskTitle,
        LinkedReminderId = _linkedReminderId,
        CompletedCycles = _completedCycles,
        SuppressReminderPopups = _presetSnapshot.SuppressReminderPopups
    };
}
