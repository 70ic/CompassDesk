using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;
using CompassDesk.Core.Config;
using CompassDesk.Core.Events;
using CompassDesk.Core.Modularity;
using CompassDesk.Diagnostics;
using CompassDesk.Module.Reminders;
using CompassDesk.Module.Wayfinder;
using Xunit;

namespace CompassDesk.Tests;

public sealed class ModuleManagerTests
{
    [Fact]
    public async Task BootAll_RespectsTopologicalOrder_AndShutdownsInReverse()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();

        var services = new ServiceRegistry(diag.CreateZoneLogger("Kernel"));
        var manager = new ModuleManager(tmp.Path, Path.Combine(tmp.Path, "logs"), services, cfg, bus, diag);

        var events = new List<string>();
        // 故意先注册依赖方 B，再注册被依赖方 A
        manager.RegisterModule(new ProbeModule("mod.b", new[] { "mod.a" }, events));
        manager.RegisterModule(new ProbeModule("mod.a", Array.Empty<string>(), events));

        await manager.BootAllAsync();
        Assert.True(manager.IsModuleRunning("mod.a"));
        Assert.True(manager.IsModuleRunning("mod.b"));
        Assert.True(events.IndexOf("start:mod.a") < events.IndexOf("start:mod.b"));

        // 强依赖保护：mod.b 运行中时禁止停用 mod.a
        var blocked = await manager.StopAndDisableModuleAsync("mod.a");
        Assert.False(blocked.Success);
        Assert.Contains("强依赖", blocked.Message);

        // 先停 mod.b，再停 mod.a 应成功
        Assert.True((await manager.StopAndDisableModuleAsync("mod.b")).Success);
        Assert.True((await manager.StopAndDisableModuleAsync("mod.a")).Success);

        await manager.EnableAndStartModuleAsync("mod.a");
        await manager.EnableAndStartModuleAsync("mod.b");
        events.Clear();

        await manager.ShutdownAllAsync();
        Assert.True(events.IndexOf("stop:mod.b") < events.IndexOf("stop:mod.a"));
    }

    [Fact]
    public async Task BootAll_DetectsMissingAndCircularDependencies_AsFaulted()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();

        var services = new ServiceRegistry(diag.CreateZoneLogger("Kernel"));
        var manager = new ModuleManager(tmp.Path, Path.Combine(tmp.Path, "logs"), services, cfg, bus, diag);

        var log = new List<string>();
        manager.RegisterModule(new ProbeModule("mod.missing", new[] { "mod.nonexistent" }, log));
        manager.RegisterModule(new ProbeModule("mod.cycle1", new[] { "mod.cycle2" }, log));
        manager.RegisterModule(new ProbeModule("mod.cycle2", new[] { "mod.cycle1" }, log));

        await manager.BootAllAsync();

        Assert.Equal(ModuleLifecycleState.Faulted, manager.GetModule("mod.missing")!.State);
        Assert.Contains("缺少必需依赖", manager.GetModule("mod.missing")!.LastError);
        Assert.Equal(ModuleLifecycleState.Faulted, manager.GetModule("mod.cycle1")!.State);
        Assert.Equal(ModuleLifecycleState.Faulted, manager.GetModule("mod.cycle2")!.State);
    }

    [Fact]
    public async Task RealModules_HotStopAndHotStart_UpdatesWayfinderSourcesAndHealth()
    {
        using var tmp = new TempDir();
        var logDir = Path.Combine(tmp.Path, "logs");
        using var diag = new DiagnosticsService(logDir, setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();

        var services = new ServiceRegistry(diag.CreateZoneLogger("Kernel"));
        var manager = new ModuleManager(tmp.Path, logDir, services, cfg, bus, diag);

        manager.RegisterModule(new WayfinderModule());
        manager.RegisterModule(new RemindersModule());

        await manager.BootAllAsync();
        var wayfinder = services.GetRequiredService<IWayfinderService>();
        var reminders = services.GetRequiredService<IReminderService>();

        Assert.True(reminders.IsSchedulerRunning);
        Assert.Contains(wayfinder.GetRegisteredSources(), s => s.SourceId == "module.reminders");

        var health = await manager.CheckAllHealthAsync();
        Assert.All(health, h => Assert.Equal(HealthStatus.Healthy, h.Status));

        // 热停用 RemindersModule
        var stopRes = await manager.StopAndDisableModuleAsync("module.reminders");
        Assert.True(stopRes.Success);
        Assert.False(reminders.IsSchedulerRunning);
        Assert.DoesNotContain(wayfinder.GetRegisteredSources(), s => s.SourceId == "module.reminders");

        // 热重启 RemindersModule
        var startRes = await manager.EnableAndStartModuleAsync("module.reminders");
        Assert.True(startRes.Success);
        Assert.True(reminders.IsSchedulerRunning);
        Assert.Contains(wayfinder.GetRegisteredSources(), s => s.SourceId == "module.reminders");

        await manager.ShutdownAllAsync();
    }

    private sealed class ProbeModule : IWorkspaceModule
    {
        private readonly List<string> _log;
        public ModuleDescriptor Descriptor { get; }

        public ProbeModule(string id, IReadOnlyList<string> deps, List<string> log)
        {
            _log = log;
            Descriptor = new ModuleDescriptor
            {
                ModuleId = id,
                DisplayName = id,
                Version = "0.2.0",
                Category = ModuleCategory.System,
                Dependencies = deps
            };
        }

        public void ConfigureServices(IServiceRegistry services, IModuleContext context) { }
        public Task InitializeAsync(IModuleContext context, CancellationToken ct = default) => Task.CompletedTask;
        public Task StartAsync(IModuleContext context, CancellationToken ct = default)
        {
            _log.Add($"start:{Descriptor.ModuleId}");
            return Task.CompletedTask;
        }
        public Task StopAsync(IModuleContext context, CancellationToken ct = default)
        {
            _log.Add($"stop:{Descriptor.ModuleId}");
            return Task.CompletedTask;
        }
        public Task ShutdownAsync(IModuleContext context, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ModuleHealthReport> CheckHealthAsync(CancellationToken ct = default) =>
            Task.FromResult(new ModuleHealthReport { ModuleId = Descriptor.ModuleId, Status = HealthStatus.Healthy, Summary = "ok" });
    }
}
