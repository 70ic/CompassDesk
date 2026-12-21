namespace CompassDesk.Contracts.Models;

public enum ReminderPriority
{
    Low,
    Normal,
    High
}

public enum ReminderRepeatRule
{
    None,
    Daily,
    Weekdays,
    Weekly
}

public sealed class ReminderItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public DateTimeOffset DueAt { get; set; } = DateTimeOffset.Now.AddHours(1);
    public ReminderRepeatRule RepeatRule { get; set; } = ReminderRepeatRule.None;
    public ReminderPriority Priority { get; set; } = ReminderPriority.Normal;
    public bool IsCompleted { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset? LastTriggeredAt { get; set; }
    public DateTimeOffset? SnoozedUntil { get; set; }
    public List<string> Tags { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public ReminderItem Clone() => new()
    {
        Id = Id,
        Title = Title,
        Description = Description,
        DueAt = DueAt,
        RepeatRule = RepeatRule,
        Priority = Priority,
        IsCompleted = IsCompleted,
        CompletedAt = CompletedAt,
        LastTriggeredAt = LastTriggeredAt,
        SnoozedUntil = SnoozedUntil,
        Tags = new List<string>(Tags),
        CreatedAt = CreatedAt
    };
}
