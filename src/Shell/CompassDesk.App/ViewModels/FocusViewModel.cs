using System.Collections.ObjectModel;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class FocusViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private bool _suppressSelectionEvents;

    private string _timerDisplay = "25:00";
    private string _phaseLabel = Loc.T("enum.focusPhase.Idle");
    private double _progressPercent;
    private LocalizedOption<FocusPreset>? _selectedPresetOption;
    private string _taskTitle = string.Empty;
    private ReminderItem? _linkedReminder;
    private LocalizedOption<ReminderItem?>? _selectedReminderOption;
    private int _customFocusMinutes = 30;
    private int _customBreakMinutes = 5;
    private bool _suppressPopups = true;
    private int _todayMinutes;
    private string _todayMinutesText = string.Empty;
    private int _todaySessions;
    private int _completedCycles;
    private bool _isRunning;
    private bool _isPaused;
    private string _statusNote = string.Empty;

    public ObservableCollection<LocalizedOption<FocusPreset>> PresetOptions { get; } = new();
    public ObservableCollection<ReminderItem> AvailableReminders { get; } = new();
    public ObservableCollection<LocalizedOption<ReminderItem?>> ReminderOptions { get; } = new();
    public ObservableCollection<FocusSessionRecord> History { get; } = new();

    public string TimerDisplay { get => _timerDisplay; set => SetProperty(ref _timerDisplay, value); }
    public string PhaseLabel { get => _phaseLabel; set => SetProperty(ref _phaseLabel, value); }
    public double ProgressPercent { get => _progressPercent; set => SetProperty(ref _progressPercent, value); }
    public string TaskTitle { get => _taskTitle; set => SetProperty(ref _taskTitle, value); }
    public ReminderItem? LinkedReminder { get => _linkedReminder; set => SetProperty(ref _linkedReminder, value); }
    public LocalizedOption<ReminderItem?>? SelectedReminderOption
    {
        get => _selectedReminderOption;
        set
        {
            if (SetProperty(ref _selectedReminderOption, value) && !_suppressSelectionEvents)
            {
                LinkedReminder = value?.Value;
            }
        }
    }
    public int CustomFocusMinutes { get => _customFocusMinutes; set => SetProperty(ref _customFocusMinutes, value); }
    public int CustomBreakMinutes { get => _customBreakMinutes; set => SetProperty(ref _customBreakMinutes, value); }
    public bool SuppressPopups { get => _suppressPopups; set => SetProperty(ref _suppressPopups, value); }
    public int TodayMinutes { get => _todayMinutes; set => SetProperty(ref _todayMinutes, value); }
    public string TodayMinutesText { get => _todayMinutesText; set => SetProperty(ref _todayMinutesText, value); }
    public int TodaySessions { get => _todaySessions; set => SetProperty(ref _todaySessions, value); }
    public int CompletedCycles { get => _completedCycles; set => SetProperty(ref _completedCycles, value); }
    public bool IsRunning { get => _isRunning; set => SetProperty(ref _isRunning, value); }
    public bool IsPaused { get => _isPaused; set => SetProperty(ref _isPaused, value); }
    public string StatusNote { get => _statusNote; set => SetProperty(ref _statusNote, value); }

    public LocalizedOption<FocusPreset>? SelectedPresetOption
    {
        get => _selectedPresetOption;
        set
        {
            if (SetProperty(ref _selectedPresetOption, value) && value is not null && !_suppressSelectionEvents)
            {
                _host.FocusService?.SelectPreset(value.Value.Id);
                SuppressPopups = value.Value.SuppressReminderPopups;
            }
        }
    }

    public RelayCommand StartCommand { get; }
    public RelayCommand StartCustomCommand { get; }
    public RelayCommand PauseOrResumeCommand { get; }
    public RelayCommand ResetCommand { get; }
    public AsyncRelayCommand SkipPhaseCommand { get; }

    public FocusViewModel(WorkspaceHost host)
    {
        _host = host;

        StartCommand = new RelayCommand(() =>
        {
            if (_host.FocusService is null) return;
            var title = string.IsNullOrWhiteSpace(TaskTitle) ? LinkedReminder?.Title : TaskTitle;
            _host.FocusService.Start(title, LinkedReminder?.Id);
            StatusNote = Loc.T("focus.msg.started");
        });

        StartCustomCommand = new RelayCommand(() =>
        {
            if (_host.FocusService is null) return;
            var title = string.IsNullOrWhiteSpace(TaskTitle) ? LinkedReminder?.Title : TaskTitle;
            _host.FocusService.StartCustomFocus(CustomFocusMinutes, CustomBreakMinutes, title, LinkedReminder?.Id, SuppressPopups);
            StatusNote = Loc.F("focus.msg.customStarted", CustomFocusMinutes, CustomBreakMinutes);
        });

        PauseOrResumeCommand = new RelayCommand(() =>
        {
            if (_host.FocusService is null) return;
            var snap = _host.FocusService.CurrentSnapshot;
            if (snap.Phase == FocusPhase.Paused)
            {
                _host.FocusService.Resume();
                StatusNote = Loc.T("focus.msg.resumed");
            }
            else if (snap.Phase != FocusPhase.Idle)
            {
                _host.FocusService.Pause();
                StatusNote = Loc.T("focus.msg.paused");
            }
        });

        ResetCommand = new RelayCommand(() =>
        {
            _host.FocusService?.Reset();
            StatusNote = Loc.T("focus.msg.reset");
        });

        SkipPhaseCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.FocusService is null) return;
            await _host.FocusService.SkipPhaseAsync();
            StatusNote = Loc.T("focus.msg.skipped");
        });

        LoadLists();
        if (_host.FocusService is not null)
        {
            ApplySnapshot(_host.FocusService.CurrentSnapshot);
        }
        else
        {
            TodayMinutesText = Loc.F("focus.todayMinutes", 0);
        }
    }

    public void RefreshLanguage()
    {
        LoadLists();
        if (_host.FocusService is not null)
        {
            ApplySnapshot(_host.FocusService.CurrentSnapshot);
        }
    }

    public void LoadLists()
    {
        _suppressSelectionEvents = true;
        try
        {
            PresetOptions.Clear();
            if (_host.FocusService is not null)
            {
                foreach (var p in _host.FocusService.GetPresets())
                {
                    PresetOptions.Add(new LocalizedOption<FocusPreset>(p, Loc.PresetName(p)));
                }

                var activeId = _host.FocusService.CurrentSnapshot.ActivePreset.Id;
                _selectedPresetOption = PresetOptions.FirstOrDefault(o => o.Value.Id == activeId) ?? PresetOptions.FirstOrDefault();
                OnPropertyChanged(nameof(SelectedPresetOption));
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }

        RefreshReminders();
        RefreshHistory();
    }

    public void RefreshReminders()
    {
        var previousId = LinkedReminder?.Id;
        _suppressSelectionEvents = true;
        try
        {
            AvailableReminders.Clear();
            ReminderOptions.Clear();
            ReminderOptions.Add(new LocalizedOption<ReminderItem?>(null, Loc.T("focus.linkedReminder.none")));

            if (_host.ModuleManager.IsModuleRunning("module.reminders") && _host.ReminderService is not null)
            {
                foreach (var r in _host.ReminderService.GetAll().Where(x => !x.IsCompleted))
                {
                    AvailableReminders.Add(r);
                    ReminderOptions.Add(new LocalizedOption<ReminderItem?>(r, r.Title));
                }
            }

            _selectedReminderOption = previousId is null
                ? ReminderOptions[0]
                : (ReminderOptions.FirstOrDefault(o => o.Value?.Id == previousId) ?? ReminderOptions[0]);
            LinkedReminder = _selectedReminderOption.Value;
            OnPropertyChanged(nameof(SelectedReminderOption));
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    public void RefreshHistory()
    {
        History.Clear();
        if (_host.FocusService is not null)
        {
            foreach (var rec in _host.FocusService.GetHistory().Take(20))
            {
                History.Add(rec);
            }
            TodayMinutes = _host.FocusService.GetTodayTotalMinutes();
            TodaySessions = _host.FocusService.GetTodaySessionCount();
        }
        else
        {
            TodayMinutes = 0;
            TodaySessions = 0;
        }
        TodayMinutesText = Loc.F("focus.todayMinutes", TodayMinutes);
    }

    public void ApplySnapshot(FocusSnapshot snapshot)
    {
        TimerDisplay = $"{(int)snapshot.Remaining.TotalMinutes:D2}:{snapshot.Remaining.Seconds:D2}";
        PhaseLabel = Loc.Enum("focusPhase", snapshot.Phase);

        var totalSeconds = Math.Max(1.0, snapshot.TotalDuration.TotalSeconds);
        ProgressPercent = Math.Clamp((totalSeconds - snapshot.Remaining.TotalSeconds) / totalSeconds * 100.0, 0, 100);
        CompletedCycles = snapshot.CompletedCycles;
        IsRunning = snapshot.Phase is FocusPhase.Focusing or FocusPhase.ShortBreak or FocusPhase.LongBreak;
        IsPaused = snapshot.Phase == FocusPhase.Paused;
    }
}
