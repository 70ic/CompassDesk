using System.Collections.ObjectModel;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class RemindersViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;

    private string _newTitle = string.Empty;
    private string _newDescription = string.Empty;
    private DateTime _newDate = DateTime.Today;
    private string _newTime = DateTime.Now.AddHours(1).ToString("HH:mm");
    private ReminderRepeatRule _newRepeatRule = ReminderRepeatRule.None;
    private ReminderPriority _newPriority = ReminderPriority.Normal;
    private string _newTags = string.Empty;
    private string _filterMode = "未完成";
    private string _statusMessage = string.Empty;

    public ObservableCollection<ReminderItem> Items { get; } = new();
    public IReadOnlyList<string> FilterOptions { get; } = new[] { "全部", "未完成", "已完成", "高优先级" };
    public IReadOnlyList<ReminderRepeatRule> RepeatRules { get; } = Enum.GetValues<ReminderRepeatRule>();
    public IReadOnlyList<ReminderPriority> Priorities { get; } = Enum.GetValues<ReminderPriority>();

    public string NewTitle { get => _newTitle; set => SetProperty(ref _newTitle, value); }
    public string NewDescription { get => _newDescription; set => SetProperty(ref _newDescription, value); }
    public DateTime NewDate { get => _newDate; set => SetProperty(ref _newDate, value); }
    public string NewTime { get => _newTime; set => SetProperty(ref _newTime, value); }
    public ReminderRepeatRule NewRepeatRule { get => _newRepeatRule; set => SetProperty(ref _newRepeatRule, value); }
    public ReminderPriority NewPriority { get => _newPriority; set => SetProperty(ref _newPriority, value); }
    public string NewTags { get => _newTags; set => SetProperty(ref _newTags, value); }
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }

    public string FilterMode
    {
        get => _filterMode;
        set
        {
            if (SetProperty(ref _filterMode, value))
            {
                Refresh();
            }
        }
    }

    public AsyncRelayCommand AddReminderCommand { get; }
    public AsyncRelayCommand ToggleCompleteCommand { get; }
    public AsyncRelayCommand SnoozeCommand { get; }
    public AsyncRelayCommand DeleteCommand { get; }

    public RemindersViewModel(WorkspaceHost host)
    {
        _host = host;

        AddReminderCommand = new AsyncRelayCommand(AddAsync);
        ToggleCompleteCommand = new AsyncRelayCommand(async param =>
        {
            if (param is ReminderItem item && _host.ReminderService is not null)
            {
                await _host.ReminderService.ToggleCompleteAsync(item.Id);
                if (_host.WayfinderService is not null)
                {
                    await _host.WayfinderService.RefreshSnapshotFromSourcesAsync();
                }
            }
        });
        SnoozeCommand = new AsyncRelayCommand(async param =>
        {
            if (param is ReminderItem item && _host.ReminderService is not null)
            {
                await _host.ReminderService.SnoozeAsync(item.Id, TimeSpan.FromMinutes(10));
                StatusMessage = $"已将「{item.Title}」延后 10 分钟。";
            }
        });
        DeleteCommand = new AsyncRelayCommand(async param =>
        {
            if (param is ReminderItem item && _host.ReminderService is not null)
            {
                await _host.ReminderService.DeleteAsync(item.Id);
                if (_host.WayfinderService is not null)
                {
                    await _host.WayfinderService.RefreshSnapshotFromSourcesAsync();
                }
                StatusMessage = $"已删除提醒「{item.Title}」。";
            }
        });

        Refresh();
    }

    private async Task AddAsync()
    {
        if (string.IsNullOrWhiteSpace(NewTitle))
        {
            StatusMessage = "请输入提醒标题。";
            return;
        }

        if (!TimeSpan.TryParse(NewTime, out var timeOfDay))
        {
            timeOfDay = DateTime.Now.AddHours(1).TimeOfDay;
        }

        var dueAt = new DateTimeOffset(NewDate.Date + timeOfDay);
        var tags = NewTags
            .Split(new[] { ',', '，', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (_host.ReminderService is null)
        {
            StatusMessage = "日常提醒模块当前未运行。";
            return;
        }

        var created = await _host.ReminderService.AddAsync(
            NewTitle,
            NewDescription,
            dueAt,
            NewRepeatRule,
            NewPriority,
            tags);

        if (_host.WayfinderService is not null)
        {
            await _host.WayfinderService.RefreshSnapshotFromSourcesAsync();
        }

        NewTitle = string.Empty;
        NewDescription = string.Empty;
        NewTags = string.Empty;
        StatusMessage = $"已创建提醒「{created.Title}」（到期：{created.DueAt:MM-dd HH:mm}）。";
    }

    public void Refresh()
    {
        if (_host.ReminderService is null)
        {
            Items.Clear();
            return;
        }
        var all = _host.ReminderService.GetAll();
        IEnumerable<ReminderItem> filtered = FilterMode switch
        {
            "未完成" => all.Where(r => !r.IsCompleted),
            "已完成" => all.Where(r => r.IsCompleted),
            "高优先级" => all.Where(r => !r.IsCompleted && r.Priority == ReminderPriority.High),
            _ => all
        };

        Items.Clear();
        foreach (var item in filtered)
        {
            Items.Add(item);
        }
    }
}
