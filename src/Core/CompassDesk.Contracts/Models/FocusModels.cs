namespace CompassDesk.Contracts.Models;

public enum FocusPhase
{
    Idle,
    Focusing,
    Paused,
    ShortBreak,
    LongBreak
}

public sealed class FocusPreset
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "经典番茄 (25/5)";
    public int FocusMinutes { get; set; } = 25;
    public int ShortBreakMinutes { get; set; } = 5;
    public int LongBreakMinutes { get; set; } = 15;
    public int CyclesBeforeLongBreak { get; set; } = 4;
    public bool SuppressReminderPopups { get; set; } = true;

    public FocusPreset Clone() => new()
    {
        Id = Id,
        Name = Name,
        FocusMinutes = FocusMinutes,
        ShortBreakMinutes = ShortBreakMinutes,
        LongBreakMinutes = LongBreakMinutes,
        CyclesBeforeLongBreak = CyclesBeforeLongBreak,
        SuppressReminderPopups = SuppressReminderPopups
    };
}

public sealed class FocusSnapshot
{
    public FocusPhase Phase { get; init; } = FocusPhase.Idle;
    public bool IsPaused { get; init; }
    public TimeSpan Remaining { get; init; }
    public TimeSpan TotalDuration { get; init; }
    public FocusPreset ActivePreset { get; init; } = new();
    public string? LinkedTaskTitle { get; init; }
    public string? LinkedReminderId { get; init; }
    public int CompletedCycles { get; init; }
    public bool SuppressReminderPopups { get; init; }
}

public sealed class FocusSessionRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string PresetName { get; set; } = string.Empty;
    public string TaskTitle { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset EndedAt { get; set; } = DateTimeOffset.Now;
    public int PlannedMinutes { get; set; }
    public int ActualMinutes { get; set; }
    public bool Completed { get; set; }
}
