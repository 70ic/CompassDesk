using CompassDesk.Contracts.Models;
using CompassDesk.Core.Config;
using CompassDesk.Core.Events;
using CompassDesk.Diagnostics;
using CompassDesk.Module.Focus;
using Xunit;

namespace CompassDesk.Tests;

public sealed class FocusServiceTests
{
    [Fact]
    public async Task FocusLifecycle_TransitionsAndPersistsHistory()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();

        var focus = new FocusService(tmp.Path, cfg, bus, diag.CreateZoneLogger("Focus"));
        await focus.InitializeAsync();

        focus.StartCustomFocus(focusMinutes: 1, breakMinutes: 1, taskTitle: "编写核心模块", suppressPopups: true);
        Assert.Equal(FocusPhase.Focusing, focus.CurrentSnapshot.Phase);
        Assert.True(focus.IsDndActive);

        focus.Pause();
        Assert.Equal(FocusPhase.Paused, focus.CurrentSnapshot.Phase);
        Assert.False(focus.IsDndActive);

        focus.Resume();
        Assert.Equal(FocusPhase.Focusing, focus.CurrentSnapshot.Phase);

        await focus.AdvanceTickAsync(TimeSpan.FromSeconds(61));
        Assert.Equal(FocusPhase.ShortBreak, focus.CurrentSnapshot.Phase);
        Assert.Equal(1, focus.GetTodaySessionCount());
        Assert.Equal(1, focus.GetTodayTotalMinutes());

        var reloaded = new FocusService(tmp.Path, cfg, bus, diag.CreateZoneLogger("Focus"));
        await reloaded.InitializeAsync();
        Assert.Single(reloaded.GetHistory());
        Assert.Equal("编写核心模块", reloaded.GetHistory()[0].TaskTitle);
    }
}
