using System.Collections.ObjectModel;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class FocusViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;

    private string _timerDisplay = "25:00";
    private string _phaseLabel = "准备专注";
    private double _progressPercent;
    private FocusPreset? _selectedPreset;
    private string _taskTitle = string.Empty;
    private ReminderItem? _linkedReminder;
    private int _customFocusMinutes = 30;
    private int _customBreakMinutes = 5;
    private bool _suppressPopups = true;
    private int _todayMinutes;
    private int _todaySessions;
    private int _completedCycles;
    private bool _isRunning;
    private bool _isPaused;
    private string _statusNote = string.Empty;

    public ObservableCollection<FocusPreset> Presets { get; } = new();
    public ObservableCollection<ReminderItem> AvailableReminders { get; } = new();
    public ObservableCollection<FocusSessionRecord> History { get; } = new();

    public string TimerDisplay { get => _timerDisplay; set => SetProperty(ref _timerDisplay, value); }
    public string PhaseLabel { get => _phaseLabel; set => SetProperty(ref _phaseLabel, value); }
    public double ProgressPercent { get => _progressPercent; set => SetProperty(ref _progressPercent, value); }
    public string TaskTitle { get => _taskTitle; set => SetProperty(ref _taskTitle, value); }
    public ReminderItem? LinkedReminder { get => _linkedReminder; set => SetProperty(ref _linkedReminder, value); }
    public int CustomFocusMinutes { get => _customFocusMinutes; set => SetProperty(ref _customFocusMinutes, value); }
    public int CustomBreakMinutes { get => _customBreakMinutes; set => SetProperty(ref _customBreakMinutes, value); }
    public bool SuppressPopups { get => _suppressPopups; set => SetProperty(ref _suppressPopups, value); }
    public int TodayMinutes { get => _todayMinutes; set => SetProperty(ref _todayMinutes, value); }
    public int TodaySessions { get => _todaySessions; set => SetProperty(ref _todaySessions, value); }
    public int CompletedCycles { get => _completedCycles; set => SetProperty(ref _completedCycles, value); }
    public bool IsRunning { get => _isRunning; set => SetProperty(ref _isRunning, value); }
    public bool IsPaused { get => _isPaused; set => SetProperty(ref _isPaused, value); }
    public string StatusNote { get => _statusNote; set => SetProperty(ref _statusNote, value); }

    public FocusPreset? SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (SetProperty(ref _selectedPreset, value) && value is not null)
            {
                _host.FocusService?.SelectPreset(value.Id);
                SuppressPopups = value.SuppressReminderPopups;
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
            StatusNote = "专注模式已启动，保持节奏！";
        });

        StartCustomCommand = new RelayCommand(() =>
        {
            if (_host.FocusService is null) return;
            var title = string.IsNullOrWhiteSpace(TaskTitle) ? LinkedReminder?.Title : TaskTitle;
            _host.FocusService.StartCustomFocus(CustomFocusMinutes, CustomBreakMinutes, title, LinkedReminder?.Id, SuppressPopups);
            StatusNote = $"已启动自定义专注：{CustomFocusMinutes} 分钟专注 / {CustomBreakMinutes} 分钟休息。";
        });

        PauseOrResumeCommand = new RelayCommand(() =>
        {
            if (_host.FocusService is null) return;
            var snap = _host.FocusService.CurrentSnapshot;
            if (snap.Phase == FocusPhase.Paused)
            {
                _host.FocusService.Resume();
                StatusNote = "已继续专注计时。";
            }
            else if (snap.Phase != FocusPhase.Idle)
            {
                _host.FocusService.Pause();
                StatusNote = "专注计时已暂停。";
            }
        });

        ResetCommand = new RelayCommand(() =>
        {
            _host.FocusService?.Reset();
            StatusNote = "计时器已重置。";
        });

        SkipPhaseCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.FocusService is null) return;
            await _host.FocusService.SkipPhaseAsync();
            StatusNote = "已切换至下一阶段。";
        });

        LoadLists();
        if (_host.FocusService is not null)
        {
            ApplySnapshot(_host.FocusService.CurrentSnapshot);
        }
    }

    public void LoadLists()
    {
        Presets.Clear();
        if (_host.FocusService is not null)
        {
            foreach (var p in _host.FocusService.GetPresets())
            {
                Presets.Add(p);
            }

            _selectedPreset = Presets.FirstOrDefault(p => p.Id == _host.FocusService.CurrentSnapshot.ActivePreset.Id) ?? Presets.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedPreset));
        }

        RefreshReminders();
        RefreshHistory();
    }

    public void RefreshReminders()
    {
        var previousId = LinkedReminder?.Id;
        AvailableReminders.Clear();
        if (_host.ModuleManager.IsModuleRunning("module.reminders") && _host.ReminderService is not null)
        {
            foreach (var r in _host.ReminderService.GetAll().Where(x => !x.IsCompleted))
            {
                AvailableReminders.Add(r);
            }
        }
        LinkedReminder = previousId is null ? null : AvailableReminders.FirstOrDefault(r => r.Id == previousId);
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
    }

    public void ApplySnapshot(FocusSnapshot snapshot)
    {
        TimerDisplay = $"{(int)snapshot.Remaining.TotalMinutes:D2}:{snapshot.Remaining.Seconds:D2}";
        PhaseLabel = snapshot.Phase switch
        {
            FocusPhase.Focusing => "深度专注中",
            FocusPhase.Paused => "已暂停",
            FocusPhase.ShortBreak => "短休息放松",
            FocusPhase.LongBreak => "长休息恢复",
            _ => "等待开始"
        };

        var totalSeconds = Math.Max(1.0, snapshot.TotalDuration.TotalSeconds);
        ProgressPercent = Math.Clamp((totalSeconds - snapshot.Remaining.TotalSeconds) / totalSeconds * 100.0, 0, 100);
        CompletedCycles = snapshot.CompletedCycles;
        IsRunning = snapshot.Phase is FocusPhase.Focusing or FocusPhase.ShortBreak or FocusPhase.LongBreak;
        IsPaused = snapshot.Phase == FocusPhase.Paused;
    }
}
