using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using CompassDesk.Core.Events;
using CompassDesk.Diagnostics;
using CompassDesk.Module.Reminders;
using Xunit;

namespace CompassDesk.Tests;

public sealed class ReminderServiceTests
{
    [Fact]
    public async Task Crud_AndPersistence_WorksCorrectly()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));

        var svc = new ReminderService(tmp.Path, bus, diag.CreateZoneLogger("Reminders"));
        await svc.InitializeAsync();
        var initialCount = svc.GetAll().Count;

        var added = await svc.AddAsync("写周报", "总结本周工作", DateTimeOffset.Now.AddHours(2), ReminderRepeatRule.None, ReminderPriority.High, new[] { "工作" });
        Assert.Equal(initialCount + 1, svc.GetAll().Count);

        var svcReloaded = new ReminderService(tmp.Path, bus, diag.CreateZoneLogger("Reminders"));
        await svcReloaded.InitializeAsync();
        Assert.Contains(svcReloaded.GetAll(), r => r.Id == added.Id && r.Title == "写周报");

        Assert.True(await svcReloaded.DeleteAsync(added.Id));
        Assert.DoesNotContain(svcReloaded.GetAll(), r => r.Id == added.Id);
    }

    [Fact]
    public async Task DueReminder_TriggersEventWithFocusDndFlag_AndSnoozeDefersIt()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));

        await File.WriteAllTextAsync(Path.Combine(tmp.Path, "reminders.json"), "[]");
        bool dnd = true;
        var triggered = new List<ReminderTriggeredEvent>();
        using var sub = bus.Subscribe<ReminderTriggeredEvent>(evt => triggered.Add(evt));

        var svc = new ReminderService(tmp.Path, bus, diag.CreateZoneLogger("Reminders"), isFocusDndActive: () => dnd);
        await svc.InitializeAsync();

        var item = await svc.AddAsync("喝水休息", "起身活动", DateTimeOffset.Now.AddMinutes(-5));
        await svc.CheckDueRemindersAsync();

        Assert.Single(triggered);
        Assert.Equal(item.Id, triggered[0].Reminder.Id);
        Assert.True(triggered[0].SuppressedByFocus);

        await svc.SnoozeAsync(item.Id, TimeSpan.FromMinutes(30));
        await svc.CheckDueRemindersAsync();
        Assert.Single(triggered);

        var entries = await svc.GetEntriesAsync();
        Assert.Contains(entries, e => e.Title == "喝水休息" && e.Kind == WayfinderEntryKind.Reminder);
    }

    [Theory]
    [InlineData(ReminderRepeatRule.Daily)]
    [InlineData(ReminderRepeatRule.Weekdays)]
    [InlineData(ReminderRepeatRule.Weekly)]
    public async Task LongOverdueReminder_SkipsMissedPeriods(ReminderRepeatRule rule)
    {
        using var tmp = new TempDir();
        var bus = new InProcessEventBus(Serilog.Log.Logger);
        using var svc = new ReminderService(tmp.Path, bus, Serilog.Log.Logger);
        await svc.InitializeAsync();
        var due = DateTimeOffset.Now.AddYears(-10).AddHours(-1);
        var item = await svc.AddAsync("旧提醒", "", due, rule);
        await svc.ToggleCompleteAsync(item.Id);
        var next = svc.GetAll().Single(r => r.Id == item.Id).DueAt;
        Assert.InRange(next, DateTimeOffset.Now, DateTimeOffset.Now.AddDays(7));
        Assert.Equal(due.TimeOfDay, next.TimeOfDay);
        if (rule == ReminderRepeatRule.Weekly) Assert.Equal(due.DayOfWeek, next.DayOfWeek);
        if (rule == ReminderRepeatRule.Weekdays)
            Assert.False(next.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
    }

    [Fact]
    public async Task CompletingRepeatingReminder_AdvancesDueDate()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));

        var svc = new ReminderService(tmp.Path, bus, diag.CreateZoneLogger("Reminders"));
        await svc.InitializeAsync();

        var originalDue = DateTimeOffset.Now.AddHours(-1);
        var daily = await svc.AddAsync("每日复盘", "", originalDue, ReminderRepeatRule.Daily);
        await svc.ToggleCompleteAsync(daily.Id);

        var after = svc.GetAll().First(r => r.Id == daily.Id);
        Assert.False(after.IsCompleted);
        Assert.True(after.DueAt > DateTimeOffset.Now);

        var friday = new DateTimeOffset(2026, 12, 18, 9, 0, 0, DateTimeOffset.Now.Offset);
        var weekday = await svc.AddAsync("工作日站会", "", friday, ReminderRepeatRule.Weekdays);
        await svc.ToggleCompleteAsync(weekday.Id);

        var afterWeekday = svc.GetAll().First(r => r.Id == weekday.Id);
        Assert.False(afterWeekday.IsCompleted);
        Assert.NotEqual(DayOfWeek.Saturday, afterWeekday.DueAt.DayOfWeek);
        Assert.NotEqual(DayOfWeek.Sunday, afterWeekday.DueAt.DayOfWeek);
    }
}
