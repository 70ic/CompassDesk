using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using CompassDesk.Contracts.Storage;
using Serilog;

namespace CompassDesk.Module.Reminders;

public sealed class ReminderService : IReminderService, IWayfinderSource, IDisposable
{
    private readonly string _storagePath;
    private readonly IEventBus _eventBus;
    private readonly ILogger _logger;
    private readonly Func<bool> _isFocusDndActive;
    private readonly Func<int> _pollIntervalSecondsProvider;
    private readonly object _lock = new();
    private readonly object _schedulerLock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private List<ReminderItem> _items = new();
    private CancellationTokenSource? _schedulerCts;
    private Task? _schedulerTask;
    private bool _loaded;

    public string SourceId => "module.reminders";
    public string DisplayName => "日常提醒";
    public bool IsSchedulerRunning
    {
        get
        {
            lock (_schedulerLock)
            {
                return _schedulerTask is { IsCompleted: false };
            }
        }
    }

    public ReminderService(
        string dataDirectory,
        IEventBus eventBus,
        ILogger logger,
        Func<bool>? isFocusDndActive = null,
        Func<int>? pollIntervalSecondsProvider = null)
    {
        Directory.CreateDirectory(dataDirectory);
        _storagePath = Path.Combine(dataDirectory, "reminders.json");
        _eventBus = eventBus;
        _logger = logger;
        _isFocusDndActive = isFocusDndActive ?? (() => false);
        _pollIntervalSecondsProvider = pollIntervalSecondsProvider ?? (() => 5);
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        try
        {
            var loaded = await JsonFileStore.LoadAsync<List<ReminderItem>>(_storagePath, ct).ConfigureAwait(false);
            loaded?.RemoveAll(r => r is null);
            if (loaded is not null)
            {
                foreach (var reminder in loaded) reminder.Tags ??= new();
            }
            if (loaded is null)
            {
                loaded = CreateInitialSamples();
                loaded.Sort(CompareReminders);
                lock (_lock)
                {
                    _items = loaded;
                    _loaded = true;
                }
                await SaveAsync(ct).ConfigureAwait(false);
                _logger.Information("首次启动提醒分区，已写入 {Count} 条示例提醒。", loaded.Count);
            }
            else
            {
                loaded.Sort(CompareReminders);
                lock (_lock)
                {
                    _items = loaded;
                    _loaded = true;
                }
                _logger.Information("已加载 {Count} 条日常提醒记录。", loaded.Count);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Error(ex, "加载日常提醒数据失败: {Path}", _storagePath);
            lock (_lock)
            {
                _items = new List<ReminderItem>();
                _loaded = true;
            }
        }
    }

    public IReadOnlyList<ReminderItem> GetAll()
    {
        lock (_lock)
        {
            var result = new ReminderItem[_items.Count];
            for (int i = 0; i < _items.Count; i++)
            {
                result[i] = _items[i].Clone();
            }
            return result;
        }
    }

    private static int CompareReminders(ReminderItem a, ReminderItem b)
    {
        int cmp = a.IsCompleted.CompareTo(b.IsCompleted);
        if (cmp != 0) return cmp;
        cmp = b.Priority.CompareTo(a.Priority);
        if (cmp != 0) return cmp;
        return (a.SnoozedUntil ?? a.DueAt).CompareTo(b.SnoozedUntil ?? b.DueAt);
    }

    public async Task<ReminderItem> AddAsync(
        string title,
        string description,
        DateTimeOffset dueAt,
        ReminderRepeatRule repeatRule = ReminderRepeatRule.None,
        ReminderPriority priority = ReminderPriority.Normal,
        IEnumerable<string>? tags = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            throw new ArgumentException("提醒标题不能为空。", nameof(title));
        }

        var item = new ReminderItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Title = title.Trim(),
            Description = (description ?? string.Empty).Trim(),
            DueAt = dueAt,
            RepeatRule = repeatRule,
            Priority = priority,
            Tags = tags?.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).Distinct().ToList() ?? new List<string>(),
            CreatedAt = DateTimeOffset.Now
        };

        lock (_lock)
        {
            _items.Add(item);
            _items.Sort(CompareReminders);
        }

        await SaveAsync(ct).ConfigureAwait(false);
        _logger.Information("新增提醒: {Title} | 到期={DueAt:yyyy-MM-dd HH:mm} | 重复={Repeat} | 优先级={Priority}",
            item.Title, item.DueAt, item.RepeatRule, item.Priority);
        _eventBus.Publish(new RemindersChangedEvent());
        return item.Clone();
    }

    public async Task<bool> UpdateAsync(ReminderItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        var clone = item.Clone();
        clone.Title = (clone.Title ?? string.Empty).Trim();
        clone.Description = (clone.Description ?? string.Empty).Trim();
        clone.Tags ??= new();

        bool updated = false;
        lock (_lock)
        {
            var idx = _items.FindIndex(i => i.Id == clone.Id);
            if (idx >= 0)
            {
                _items[idx] = clone;
                _items.Sort(CompareReminders);
                updated = true;
            }
        }

        if (updated)
        {
            await SaveAsync(ct).ConfigureAwait(false);
            _logger.Information("更新提醒: {Title} ({Id})", clone.Title, clone.Id);
            _eventBus.Publish(new RemindersChangedEvent());
        }

        return updated;
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken ct = default)
    {
        int removed;
        lock (_lock)
        {
            removed = _items.RemoveAll(i => i.Id == id);
        }

        if (removed > 0)
        {
            await SaveAsync(ct).ConfigureAwait(false);
            _logger.Information("删除提醒: {Id}", id);
            _eventBus.Publish(new RemindersChangedEvent());
            return true;
        }

        return false;
    }

    public async Task<bool> ToggleCompleteAsync(string id, CancellationToken ct = default)
    {
        bool changed = false;
        string? logMsg = null;

        lock (_lock)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item is not null)
            {
                if (!item.IsCompleted && item.RepeatRule != ReminderRepeatRule.None)
                {
                    var nextDue = ComputeNextDue(item.DueAt, item.RepeatRule, DateTimeOffset.Now);
                    item.DueAt = nextDue;
                    item.SnoozedUntil = null;
                    item.LastTriggeredAt = null;
                    item.CompletedAt = DateTimeOffset.Now;
                    logMsg = $"已完成重复提醒「{item.Title}」({item.RepeatRule})，已顺延至 {nextDue:yyyy-MM-dd HH:mm}";
                }
                else
                {
                    item.IsCompleted = !item.IsCompleted;
                    item.CompletedAt = item.IsCompleted ? DateTimeOffset.Now : null;
                    if (item.IsCompleted)
                    {
                        item.SnoozedUntil = null;
                    }
                    logMsg = $"提醒状态变更「{item.Title}」 -> IsCompleted={item.IsCompleted}";
                }
                changed = true;
                _items.Sort(CompareReminders);
            }
        }

        if (changed)
        {
            await SaveAsync(ct).ConfigureAwait(false);
            if (logMsg is not null)
            {
                _logger.Information("{Message}", logMsg);
            }
            _eventBus.Publish(new RemindersChangedEvent());
        }

        return changed;
    }

    public async Task<bool> SnoozeAsync(string id, TimeSpan duration, CancellationToken ct = default)
    {
        if (duration <= TimeSpan.Zero)
        {
            duration = TimeSpan.FromMinutes(10);
        }

        bool updated = false;
        DateTimeOffset snoozedUntil = default;
        string? title = null;

        lock (_lock)
        {
            var item = _items.FirstOrDefault(i => i.Id == id);
            if (item is not null && !item.IsCompleted)
            {
                snoozedUntil = DateTimeOffset.Now.Add(duration);
                item.SnoozedUntil = snoozedUntil;
                title = item.Title;
                _items.Sort(CompareReminders);
                updated = true;
            }
        }

        if (updated)
        {
            await SaveAsync(ct).ConfigureAwait(false);
            _logger.Information("已延后提醒「{Title}」至 {SnoozedUntil:HH:mm:ss}", title, snoozedUntil);
            _eventBus.Publish(new RemindersChangedEvent());
        }

        return updated;
    }

    public async Task CheckDueRemindersAsync(CancellationToken ct = default)
    {
        if (!_loaded)
        {
            return;
        }

        var now = DateTimeOffset.Now;
        ct.ThrowIfCancellationRequested();
        List<ReminderItem>? triggered = null;

        lock (_lock)
        {
            foreach (var item in _items)
            {
                if (item.IsCompleted)
                {
                    continue;
                }

                var effectiveDue = item.SnoozedUntil ?? item.DueAt;
                if (effectiveDue <= now && (!item.LastTriggeredAt.HasValue || item.LastTriggeredAt.Value < effectiveDue))
                {
                    item.LastTriggeredAt = now;
                    (triggered ??= new()).Add(item.Clone());
                }
            }
        }

        if (triggered is null)
        {
            return;
        }

        await SaveAsync(ct).ConfigureAwait(false);
        var dnd = _isFocusDndActive();
        foreach (var item in triggered)
        {
            _logger.Information("触发日常提醒: {Title} | 专注免打扰={Suppressed}", item.Title, dnd);
            _eventBus.Publish(new ReminderTriggeredEvent(item, dnd));
        }
        _eventBus.Publish(new RemindersChangedEvent());
    }

    public void StartScheduler()
    {
        lock (_schedulerLock)
        {
            if (_schedulerTask is { IsCompleted: false })
            {
                return;
            }

            var cts = new CancellationTokenSource();
            var ct = cts.Token;
            _schedulerCts = cts;
            _schedulerTask = Task.Run(async () =>
            {
                _logger.Information("日常提醒调度器已启动。");
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await CheckDueRemindersAsync(ct).ConfigureAwait(false);
                        var seconds = Math.Max(1, _pollIntervalSecondsProvider());
                        await Task.Delay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, "提醒调度循环发生异常，将在 5 秒后重试。");
                        try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); } catch { break; }
                    }
                }
                _logger.Information("日常提醒调度器已停止。");
            }, ct);
        }
    }

    public void StopScheduler()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_schedulerLock)
        {
            cts = _schedulerCts;
            task = _schedulerTask;
            _schedulerCts = null;
            _schedulerTask = null;
        }

        if (cts is null)
        {
            return;
        }

        try { cts.Cancel(); } catch { /* 忽略取消异常 */ }
        var finished = true;
        if (task is not null)
        {
            try { finished = task.Wait(TimeSpan.FromSeconds(2)); } catch { /* 忽略退出等待异常 */ }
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

    public Task<IReadOnlyList<WayfinderEntry>> GetEntriesAsync(CancellationToken ct = default)
    {
        var entries = GetAll()
            .Where(r => !r.IsCompleted)
            .Select(r => new WayfinderEntry
            {
                Id = $"reminder:{r.Id}",
                Title = r.Title,
                Subtitle = $"到期时间: {(r.SnoozedUntil ?? r.DueAt):yyyy-MM-dd HH:mm} | 优先级: {r.Priority}",
                TargetPath = $"compassdesk://zone/reminders/{r.Id}",
                Kind = WayfinderEntryKind.Reminder,
                Category = "日常提醒",
                BreadcrumbGuide = $"日常提醒 › {r.Priority} › {(r.SnoozedUntil ?? r.DueAt):MM-dd HH:mm}",
                GuideNote = string.IsNullOrWhiteSpace(r.Description) ? "在日常提醒分区查看或完成此事项" : r.Description,
                Keywords = new List<string>(r.Tags) { "提醒", "待办", "todo", r.Priority.ToString() },
                SourceId = SourceId,
                SourceName = DisplayName,
                LastModified = r.CreatedAt
            })
            .ToList();

        return Task.FromResult<IReadOnlyList<WayfinderEntry>>(entries);
    }

    public bool CanExecute(WayfinderEntry entry) => entry.Kind == WayfinderEntryKind.Reminder;

    public async Task<bool> ExecuteAsync(WayfinderEntry entry, CancellationToken ct = default)
    {
        var id = entry.Id.StartsWith("reminder:", StringComparison.OrdinalIgnoreCase)
            ? entry.Id["reminder:".Length..]
            : entry.Id;
        return await ToggleCompleteAsync(id, ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        StopScheduler();
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        await _saveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<ReminderItem> snapshot;
            lock (_lock)
            {
                snapshot = _items.Select(i => i.Clone()).ToList();
            }
            await JsonFileStore.SaveAsync(_storagePath, snapshot, ct).ConfigureAwait(false);
        }
        finally
        {
            _saveGate.Release();
        }
    }

    private static DateTimeOffset ComputeNextDue(DateTimeOffset currentDue, ReminderRepeatRule rule, DateTimeOffset now)
    {
        // 按原到期时间直接跳到下一次，避免旧提醒积压多年后仍然逾期。
        var days = Math.Max(0, (now - currentDue).Days);
        var period = rule == ReminderRepeatRule.Weekly ? 7 : 1;
        var candidate = currentDue.AddDays((days / period + 1) * period);
        if (rule == ReminderRepeatRule.Weekdays)
        {
            if (candidate.DayOfWeek == DayOfWeek.Saturday) candidate = candidate.AddDays(2);
            else if (candidate.DayOfWeek == DayOfWeek.Sunday) candidate = candidate.AddDays(1);
        }
        return candidate;
    }

    private static List<ReminderItem> CreateInitialSamples() => new()
    {
        new ReminderItem
        {
            Id = "sample.daily",
            Title = "每日复盘",
            Description = "",
            DueAt = new DateTimeOffset(DateTime.Today.AddHours(18).AddDays(DateTime.Now.Hour >= 18 ? 1 : 0)),
            Priority = ReminderPriority.Normal,
            RepeatRule = ReminderRepeatRule.Daily,
            Tags = new List<string> { "每日" }
        }
    };
}
