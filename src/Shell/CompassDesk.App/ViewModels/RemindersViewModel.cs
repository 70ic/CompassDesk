using System.Collections.ObjectModel;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class ReminderRowViewModel
{
    public ReminderItem Item { get; }
    public string Title => Item.Title;
    public string Description => Item.Description;
    public string PriorityLabel { get; }
    public string RepeatLabel { get; }
    public string DueAtText => Item.DueAt.ToString("MM-dd HH:mm");

    public ReminderRowViewModel(ReminderItem item)
    {
        Item = item;
        PriorityLabel = Loc.Enum("priority", item.Priority);
        RepeatLabel = Loc.Enum("repeat", item.RepeatRule);
    }
}

public sealed class RemindersViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private bool _suppressSelectionEvents;

    private string _newTitle = string.Empty;
    private string _newDescription = string.Empty;
    private DateTime _newDate = DateTime.Today;
    private string _newTime = DateTime.Now.AddHours(1).ToString("HH:mm");
    private string _newTags = string.Empty;
    private string _filterKey = "Pending";
    private ReminderRepeatRule _repeatRule = ReminderRepeatRule.None;
    private ReminderPriority _priority = ReminderPriority.Normal;
    private LocalizedOption<string>? _selectedFilter;
    private LocalizedOption<ReminderRepeatRule>? _selectedRepeatRule;
    private LocalizedOption<ReminderPriority>? _selectedPriority;
    private string _statusMessage = string.Empty;

    public ObservableCollection<ReminderRowViewModel> Items { get; } = new();
    public ObservableCollection<LocalizedOption<string>> FilterOptions { get; } = new();
    public ObservableCollection<LocalizedOption<ReminderRepeatRule>> RepeatRuleOptions { get; } = new();
    public ObservableCollection<LocalizedOption<ReminderPriority>> PriorityOptions { get; } = new();

    public string NewTitle { get => _newTitle; set => SetProperty(ref _newTitle, value); }
    public string NewDescription { get => _newDescription; set => SetProperty(ref _newDescription, value); }
    public DateTime NewDate { get => _newDate; set => SetProperty(ref _newDate, value); }
    public string NewTime { get => _newTime; set => SetProperty(ref _newTime, value); }
    public string NewTags { get => _newTags; set => SetProperty(ref _newTags, value); }
    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }

    public LocalizedOption<string>? SelectedFilter
    {
        get => _selectedFilter;
        set
        {
            if (SetProperty(ref _selectedFilter, value) && value is not null && !_suppressSelectionEvents)
            {
                _filterKey = value.Value;
                Refresh();
            }
        }
    }

    public LocalizedOption<ReminderRepeatRule>? SelectedRepeatRule
    {
        get => _selectedRepeatRule;
        set
        {
            if (SetProperty(ref _selectedRepeatRule, value) && value is not null && !_suppressSelectionEvents)
            {
                _repeatRule = value.Value;
            }
        }
    }

    public LocalizedOption<ReminderPriority>? SelectedPriority
    {
        get => _selectedPriority;
        set
        {
            if (SetProperty(ref _selectedPriority, value) && value is not null && !_suppressSelectionEvents)
            {
                _priority = value.Value;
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
                StatusMessage = Loc.F("reminders.msg.snoozed", item.Title);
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
                StatusMessage = Loc.F("reminders.msg.deleted", item.Title);
            }
        });

        RebuildOptions();
        Refresh();
    }

    public void RefreshLanguage()
    {
        RebuildOptions();
        Refresh();
    }

    private void RebuildOptions()
    {
        _suppressSelectionEvents = true;
        try
        {
            FilterOptions.Clear();
            FilterOptions.Add(new LocalizedOption<string>("All", Loc.T("enum.reminderFilter.All")));
            FilterOptions.Add(new LocalizedOption<string>("Pending", Loc.T("enum.reminderFilter.Pending")));
            FilterOptions.Add(new LocalizedOption<string>("Completed", Loc.T("enum.reminderFilter.Completed")));
            FilterOptions.Add(new LocalizedOption<string>("High", Loc.T("enum.reminderFilter.High")));
            _selectedFilter = FilterOptions.FirstOrDefault(f => f.Value == _filterKey) ?? FilterOptions[1];
            OnPropertyChanged(nameof(SelectedFilter));

            RepeatRuleOptions.Clear();
            foreach (var r in Enum.GetValues<ReminderRepeatRule>())
            {
                RepeatRuleOptions.Add(new LocalizedOption<ReminderRepeatRule>(r, Loc.Enum("repeat", r)));
            }
            _selectedRepeatRule = RepeatRuleOptions.FirstOrDefault(r => r.Value == _repeatRule) ?? RepeatRuleOptions[0];
            OnPropertyChanged(nameof(SelectedRepeatRule));

            PriorityOptions.Clear();
            foreach (var p in Enum.GetValues<ReminderPriority>())
            {
                PriorityOptions.Add(new LocalizedOption<ReminderPriority>(p, Loc.Enum("priority", p)));
            }
            _selectedPriority = PriorityOptions.FirstOrDefault(p => p.Value == _priority) ?? PriorityOptions[0];
            OnPropertyChanged(nameof(SelectedPriority));
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private async Task AddAsync()
    {
        if (string.IsNullOrWhiteSpace(NewTitle))
        {
            StatusMessage = Loc.T("reminders.msg.titleRequired");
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
            StatusMessage = Loc.T("reminders.msg.moduleStopped");
            return;
        }

        var created = await _host.ReminderService.AddAsync(
            NewTitle,
            NewDescription,
            dueAt,
            _repeatRule,
            _priority,
            tags);

        if (_host.WayfinderService is not null)
        {
            await _host.WayfinderService.RefreshSnapshotFromSourcesAsync();
        }

        NewTitle = string.Empty;
        NewDescription = string.Empty;
        NewTags = string.Empty;
        StatusMessage = Loc.F("reminders.msg.created", created.Title, created.DueAt.ToString("MM-dd HH:mm"));
    }

    public void Refresh()
    {
        if (_host.ReminderService is null)
        {
            Items.Clear();
            return;
        }
        var all = _host.ReminderService.GetAll();
        IEnumerable<ReminderItem> filtered = _filterKey switch
        {
            "Pending" => all.Where(r => !r.IsCompleted),
            "Completed" => all.Where(r => r.IsCompleted),
            "High" => all.Where(r => !r.IsCompleted && r.Priority == ReminderPriority.High),
            _ => all
        };

        Items.Clear();
        foreach (var item in filtered)
        {
            Items.Add(new ReminderRowViewModel(item));
        }
    }
}
