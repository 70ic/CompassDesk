using System.Collections.Concurrent;
using System.Reflection;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using CompassDesk.Contracts.Storage;
using CompassDesk.Core.Config;
using CompassDesk.Core.Events;
using CompassDesk.Core.Localization;
using CompassDesk.Core.Modularity;
using CompassDesk.Core.Plugins;
using CompassDesk.Diagnostics;
using CompassDesk.Module.Focus;
using CompassDesk.Module.Reminders;
using CompassDesk.Module.Wayfinder;
using Xunit;

namespace CompassDesk.Tests;

[Trait("Category", "Stress")]
public sealed class StressTests
{
    private static readonly string Configuration =
        typeof(StressTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;

    [Fact]
    public async Task WorkspaceConfigService_ConcurrentUpdates_NeverLoseMutationsOrEmitStaleEvent()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();

        WorkspaceConfig? lastEvent = null;
        var eventLock = new object();
        using var sub = bus.Subscribe<ConfigChangedEvent>(evt =>
        {
            lock (eventLock)
            {
                lastEvent = evt.Config;
            }
        });

        var expectedIds = new List<string>(240);
        for (int t = 0; t < 16; t++)
        {
            for (int i = 0; i < 15; i++)
            {
                expectedIds.Add($"extra-{t:D2}-{i:D2}");
            }
        }

        var tasks = Enumerable.Range(0, 16).Select(t => Task.Run(async () =>
        {
            for (int i = 0; i < 15; i++)
            {
                var id = $"extra-{t:D2}-{i:D2}";
                var poll = 1 + ((t + i) % 10);
                await cfg.UpdateAsync(c =>
                {
                    c.ExtraPluginDirectories.Add(id);
                    c.ReminderCheckIntervalSeconds = poll;
                });
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        var mem = cfg.Current;
        var reloaded = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await reloaded.LoadAsync();
        var disk = reloaded.Current;

        WorkspaceConfig? evtCfg;
        lock (eventLock)
        {
            evtCfg = lastEvent;
        }

        Assert.NotNull(evtCfg);
        foreach (var id in expectedIds)
        {
            Assert.Contains(id, mem.ExtraPluginDirectories);
            Assert.Contains(id, disk.ExtraPluginDirectories);
            Assert.Contains(id, evtCfg!.ExtraPluginDirectories);
        }
        Assert.Equal(mem.ReminderCheckIntervalSeconds, disk.ReminderCheckIntervalSeconds);
        Assert.Equal(mem.ReminderCheckIntervalSeconds, evtCfg!.ReminderCheckIntervalSeconds);
    }

    [Fact]
    public async Task ReminderService_HighConcurrencyCrudAndScheduler_PersistsExactState()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        using var svc = new ReminderService(tmp.Path, bus, diag.CreateZoneLogger("Reminders"), pollIntervalSecondsProvider: () => 1);
        await svc.InitializeAsync();

        var addedIds = new ConcurrentBag<string>();
        var schedulerStorm = Task.Run(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                svc.StartScheduler();
                if (i % 3 == 0)
                {
                    svc.StopScheduler();
                }
            }
        });

        var workers = Enumerable.Range(0, 16).Select(worker => Task.Run(async () =>
        {
            for (int i = 0; i < 13; i++)
            {
                var idx = worker * 13 + i;
                if (idx >= 200) break;

                var item = await svc.AddAsync(
                    $"Stress-{worker}-{i}",
                    "desc",
                    DateTimeOffset.Now.AddMinutes(idx % 4 == 0 ? -5 : 30),
                    ReminderRepeatRule.None,
                    (ReminderPriority)(idx % 3),
                    new[] { "stress" });
                addedIds.Add(item.Id);

                if (i % 3 == 0)
                {
                    await svc.SnoozeAsync(item.Id, TimeSpan.FromMinutes(15));
                }
                else if (i % 3 == 1)
                {
                    await svc.ToggleCompleteAsync(item.Id);
                }
                else
                {
                    item.Title = $"Updated-{worker}-{i}";
                    await svc.UpdateAsync(item);
                }

                if (i == 12 && worker % 2 == 0)
                {
                    await svc.DeleteAsync(item.Id);
                }

                if (i % 4 == 0)
                {
                    await svc.CheckDueRemindersAsync();
                }
            }
        })).ToArray();

        await Task.WhenAll(workers.Append(schedulerStorm));
        svc.StopScheduler();
        Assert.False(svc.IsSchedulerRunning);

        using var reloaded = new ReminderService(tmp.Path, bus, diag.CreateZoneLogger("Reminders"));
        await reloaded.InitializeAsync();

        var memMap = svc.GetAll().ToDictionary(r => r.Id, r => (r.Title, r.IsCompleted));
        var diskMap = reloaded.GetAll().ToDictionary(r => r.Id, r => (r.Title, r.IsCompleted));
        Assert.Equal(memMap.Count, diskMap.Count);
        foreach (var (id, state) in memMap)
        {
            Assert.True(diskMap.TryGetValue(id, out var diskState), $"Missing reminder {id} on disk");
            Assert.Equal(state, diskState);
        }
    }

    [Fact]
    public async Task FocusService_ConcurrentTickAndSkipStorm_NeverSkipsBreakOrCorruptsHistory()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();
        using var svc = new FocusService(tmp.Path, cfg, bus, diag.CreateZoneLogger("Focus"));
        await svc.InitializeAsync();

        for (int round = 1; round <= 25; round++)
        {
            // breakMinutes=15 (> 8 * 1min) so concurrent 1-min ticks after focus completes
            // cannot legitimately exhaust the entire break phase and reach Idle.
            svc.StartCustomFocus(focusMinutes: 1, breakMinutes: 15, taskTitle: $"Round-{round}");
            var ticks = Enumerable.Range(0, 8)
                .Select(_ => Task.Run(() => svc.AdvanceTickAsync(TimeSpan.FromMinutes(1))))
                .ToArray();
            await Task.WhenAll(ticks);

            var phase = svc.CurrentSnapshot.Phase;
            Assert.True(phase is FocusPhase.ShortBreak or FocusPhase.LongBreak,
                $"Round {round}: expected ShortBreak/LongBreak, got {phase}");
            Assert.Equal(round, svc.GetHistory().Count);
        }

        // Ticker start/stop & pause/resume/custom storm
        var tickerTasks = Enumerable.Range(0, 6).Select(i => Task.Run(() =>
        {
            for (int k = 0; k < 20; k++)
            {
                svc.StartTicker();
                if ((i + k) % 2 == 0) svc.Pause();
                else svc.Resume();
                if ((i + k) % 5 == 0) svc.StartCustomFocus(1, 1, $"Storm-{i}-{k}");
                if (k % 3 == 0) svc.StopTicker();
            }
        })).ToArray();
        await Task.WhenAll(tickerTasks);
        svc.StopTicker();
        Assert.False(svc.IsTickerRunning);

        using var reloaded = new FocusService(tmp.Path, cfg, bus, diag.CreateZoneLogger("Focus"));
        await reloaded.InitializeAsync();
        Assert.Equal(svc.GetHistory().Count, reloaded.GetHistory().Count);
    }

    [Fact]
    public async Task Wayfinder_LargeScaleIndexAndConcurrentSearch_StaysFastAndConsistent()
    {
        using var tmp = new TempDir();
        var dataDir = Path.Combine(tmp.Path, "data");
        var logDir = Path.Combine(dataDir, "logs");
        var scanDir = Path.Combine(tmp.Path, "tree");
        Directory.CreateDirectory(scanDir);

        // 64 subdirs x 50 files = 3,200 files (> MaxEntriesPerRoot 3,000)
        for (int d = 0; d < 64; d++)
        {
            var sub = Path.Combine(scanDir, $"alpha_{d:D2}");
            Directory.CreateDirectory(sub);
            for (int f = 0; f < 50; f++)
            {
                File.WriteAllText(Path.Combine(sub, $"beta_{d:D2}_{f:D2}.txt"), "x");
            }
        }

        using var diag = new DiagnosticsService(logDir, setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(dataDir, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();
        await cfg.UpdateAsync(c =>
        {
            c.WayfinderRoots = new List<WayfinderIndexRoot>
            {
                new() { Id = "r.large", DisplayName = "LargeTree", RootPath = scanDir, MaxDepth = 2, Enabled = true }
            };
        });

        var svc = new WayfinderService(dataDir, logDir, cfg, bus, diag.CreateZoneLogger("Wayfinder"));
        await svc.InitializeAsync();
        await svc.RebuildIndexAsync();

        var fileSourceCount = await svc.GetRegisteredSources().Single(s => s.SourceId == "builtin.files").GetEntriesAsync();
        Assert.InRange(fileSourceCount.Count, 1, LocalFileIndexSource.MaxEntriesPerRoot);

        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();

        var queries = new[] { "", "alpha", "beta_10", "alpha\tbeta", "LargeTree", "中文不存在", "wp", "a\\b" };
        var searchTasks = Enumerable.Range(0, 6).Select(w => Task.Run(() =>
        {
            for (int i = 0; i < 100; i++)
            {
                var q = queries[(w + i) % queries.Length];
                var res = svc.Search(q, limit: 30);
                Assert.NotNull(res);
            }
        })).ToArray();

        var wpTasks = Enumerable.Range(0, 4).Select(w => Task.Run(async () =>
        {
            for (int i = 0; i < 20; i++)
            {
                var wp = await svc.AddCustomWaypointAsync($"WP-{w}-{i}", scanDir, "Stress", "note", new[] { "wp", $"tag{w}" });
                if (i % 2 == 0)
                {
                    await svc.DeleteCustomWaypointAsync(wp.Id);
                }
            }
        })).ToArray();

        var rebuildTask = Task.Run(async () =>
        {
            await svc.RebuildIndexAsync();
            try { await svc.RebuildIndexAsync(preCancelled.Token); } catch (OperationCanceledException) { }
            await svc.RebuildIndexAsync();
        });

        await Task.WhenAll(searchTasks.Concat(wpTasks).Append(rebuildTask));
        Assert.False(svc.Status.IsIndexing);
        Assert.NotEmpty(svc.Search("beta_00_00"));

        var reloadedWp = new CustomWaypointSource(dataDir, logDir, diag.CreateZoneLogger("Wayfinder"));
        await reloadedWp.InitializeAsync();
        var memWps = svc.GetCustomWaypoints().Select(w => w.Id).OrderBy(x => x).ToArray();
        var diskWps = reloadedWp.GetAll().Select(w => w.Id).OrderBy(x => x).ToArray();
        Assert.Equal(memWps, diskWps);
    }

    [Fact]
    public async Task Diagnostics_HighThroughputLogFlood_PreservesRingBufferAndAtomicClose()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(tmp.Path, minimumLevel: "Debug", setAsGlobalLogger: false, memoryCapacity: 2000);
        var stopBg = 0;

        var floodTasks = Enumerable.Range(0, 16).Select(t => Task.Run(() =>
        {
            var logger = diag.CreateZoneLogger($"Flood{t}");
            for (int i = 0; i < 750; i++)
            {
                switch (i % 3)
                {
                    case 0: logger.Debug("dbg {T} {I}", t, i); break;
                    case 1: logger.Information("inf {T} {I}", t, i); break;
                    default: logger.Warning("wrn {T} {I}", t, i); break;
                }
            }
        })).ToArray();

        var readerTask = Task.Run(() =>
        {
            var levels = new[] { "Debug", "Information", "Warning" };
            int n = 0;
            while (Volatile.Read(ref stopBg) == 0)
            {
                var recent = diag.GetRecentLogs(maxCount: 5000);
                Assert.True(recent.Count <= 2000);
                if (n % 25 == 0) diag.SetMinimumLevel(levels[(n / 25) % levels.Length]);
                if (n % 40 == 0) diag.ClearInMemoryLogs();
                n++;
            }
        });

        var reportPath = Path.Combine(tmp.Path, "stress-report.txt");
        var exportTask = Task.Run(async () =>
        {
            for (int i = 0; i < 5; i++)
            {
                await diag.ExportDiagnosticsReportAsync(reportPath, $"round-{i}");
            }
        });

        await Task.WhenAll(floodTasks.Append(exportTask));
        Volatile.Write(ref stopBg, 1);
        await readerTask;

        Assert.True(diag.GetRecentLogs(maxCount: 5000).Count <= 2000);
        Assert.True(File.Exists(reportPath));
        var text = await File.ReadAllTextAsync(reportPath);
        Assert.Contains("rc0.1.0", text);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => diag.FlushAndClose())));
    }

    [Fact]
    public async Task ModuleManager_ConcurrentHotToggleReorderAndHealthChecks_PreservesInvariants()
    {
        using var tmp = new TempDir();
        var logDir = Path.Combine(tmp.Path, "logs");
        using var diag = new DiagnosticsService(logDir, setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();
        var services = new ServiceRegistry(diag.CreateZoneLogger("Kernel"));
        var manager = new ModuleManager(tmp.Path, logDir, services, cfg, bus, diag);

        var violations = new ConcurrentBag<string>();
        var probeA = new ConcurrencyProbeModule("mod.probe.a", Array.Empty<string>(), violations, 1);
        var probeB = new ConcurrencyProbeModule("mod.probe.b", new[] { "mod.probe.a" }, violations, 2);

        manager.RegisterModule(probeA);
        manager.RegisterModule(probeB);
        manager.RegisterModule(new WayfinderModule());
        manager.RegisterModule(new RemindersModule());
        await manager.BootAllAsync();

        var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
        {
            for (int k = 0; k < 15; k++)
            {
                switch ((i + k) % 6)
                {
                    case 0: await manager.StopAndDisableModuleAsync("mod.probe.b"); break;
                    case 1: await manager.EnableAndStartModuleAsync("mod.probe.b"); break;
                    case 2: await manager.StopAndDisableModuleAsync("mod.probe.a"); break;
                    case 3: await manager.EnableAndStartModuleAsync("mod.probe.a"); break;
                    case 4: await manager.MoveModuleAsync("mod.probe.a", (i % 2 == 0) ? 1 : -1); break;
                    default: await manager.CheckAllHealthAsync(); break;
                }

                if (manager.IsModuleRunning("mod.probe.b") && !manager.IsModuleRunning("mod.probe.a"))
                {
                    violations.Add("Invariant broken: mod.probe.b running while mod.probe.a is not running.");
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);
        Assert.Empty(violations);

        var reloadedCfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await reloadedCfg.LoadAsync();
        var diskPrefs = reloadedCfg.Current.ModulePreferences.ToDictionary(p => p.ModuleId, StringComparer.OrdinalIgnoreCase);
        foreach (var mod in manager.GetAllModules())
        {
            if (diskPrefs.TryGetValue(mod.Descriptor.ModuleId, out var pref))
            {
                Assert.Equal(mod.Enabled, pref.Enabled);
                Assert.Equal(mod.Order, pref.Order);
            }
        }

        await manager.ShutdownAllAsync();
    }

    [Fact]
    public async Task PluginHost_ConcurrentSetEnabledAndReloadWithBrokenPackages_IsolatesFaults()
    {
        using var tmp = new TempDir();
        var dataDir = Path.Combine(tmp.Path, "data");
        var logDir = Path.Combine(dataDir, "logs");
        var pluginDir = Path.Combine(tmp.Path, "plugins");
        Directory.CreateDirectory(pluginDir);

        var repoRoot = FindRepoRoot();
        CopyPackage(Path.Combine(repoRoot, "src", "Modules", "CompassDesk.Module.Wayfinder", "bin", Configuration, "net8.0"),
            Path.Combine(pluginDir, "CompassDesk.Module.Wayfinder"), "CompassDesk.Module.Wayfinder.dll");
        CopyPackage(Path.Combine(repoRoot, "src", "Modules", "CompassDesk.Module.Reminders", "bin", Configuration, "net8.0"),
            Path.Combine(pluginDir, "CompassDesk.Module.Reminders"), "CompassDesk.Module.Reminders.dll");
        CopyPackage(Path.Combine(repoRoot, "src", "Modules", "CompassDesk.Module.Focus", "bin", Configuration, "net8.0"),
            Path.Combine(pluginDir, "CompassDesk.Module.Focus"), "CompassDesk.Module.Focus.dll");
        CopyPackage(Path.Combine(repoRoot, "plugins", "CompassDesk.Plugin.QuickGuide", "bin", Configuration, "net8.0"),
            Path.Combine(pluginDir, "QuickGuide"), "CompassDesk.Plugin.QuickGuide.dll");

        var brokenJsonDir = Path.Combine(pluginDir, "BrokenJson");
        Directory.CreateDirectory(brokenJsonDir);
        await File.WriteAllTextAsync(Path.Combine(brokenJsonDir, "plugin.json"), "{ bad json");

        var missingDllDir = Path.Combine(pluginDir, "MissingDll");
        Directory.CreateDirectory(missingDllDir);
        await JsonFileStore.SaveAsync(Path.Combine(missingDllDir, "plugin.json"),
            new PluginManifest { Id = "broken.missing", Name = "Missing", EntryAssembly = "Nope.dll", Tier = PluginTier.UserPlugin });

        using var diag = new DiagnosticsService(logDir, setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(dataDir, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();
        var services = new ServiceRegistry(diag.CreateZoneLogger("Kernel"));
        var contributions = new ZoneContributionRegistry(diag.CreateZoneLogger("Plugins"));
        var modules = new ModuleManager(dataDir, logDir, services, cfg, bus, diag);
        var host = new PluginHostService(pluginDir, cfg, diag, bus, services, modules, contributions);

        await host.LoadBuiltInModulesAsync();
        await modules.BootPendingModulesAsync();
        await host.LoadUserExtensionsAsync();

        var ops = Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
        {
            if (i % 3 == 0) await host.ReloadAllAsync();
            else await host.SetPluginEnabledAsync("compassdesk.plugin.quickguide", i % 2 == 0);
        })).ToArray();
        await Task.WhenAll(ops);

        await host.SetPluginEnabledAsync("compassdesk.plugin.quickguide", true);
        Assert.True(modules.IsModuleRunning("module.wayfinder"));
        Assert.True(modules.IsModuleRunning("module.reminders"));
        Assert.True(modules.IsModuleRunning("module.focus"));
        Assert.Equal(PluginLoadState.Loaded, host.Plugins.Single(p => p.Manifest.Id == "compassdesk.plugin.quickguide").State);
        Assert.Equal(PluginLoadState.Failed, host.Plugins.Single(p => p.DirectoryPath == brokenJsonDir).State);
        Assert.Equal(PluginLoadState.Failed, host.Plugins.Single(p => p.DirectoryPath == missingDllDir).State);

        await modules.ShutdownAllAsync();
        await host.ShutdownAsync();
    }

    [Fact]
    public async Task Localization_ConcurrentReloadSwitchAndLookup_HandlesCorruptFilesAndNullKeys()
    {
        using var tmp = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(tmp.Path, "zh-CN.json"),
            """{"_meta":{"code":"zh-CN","name":"简体中文"},"hello":"你好 {0}"}""");
        await File.WriteAllTextAsync(Path.Combine(tmp.Path, "en-US.json"),
            """{"_meta":{"code":"en-US","name":"English"},"hello":"Hello {0}"}""");
        await File.WriteAllTextAsync(Path.Combine(tmp.Path, "broken.json"), "{ invalid json");

        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var loc = new LocalizationService(tmp.Path, bus, diag.CreateZoneLogger("Localization"));

        var tasks = Enumerable.Range(0, 16).Select(t => Task.Run(() =>
        {
            for (int i = 0; i < 60; i++)
            {
                if (i % 15 == 0) loc.ReloadAvailableLanguages();
                loc.SetLanguage((t + i) % 3 == 0 ? "zh-CN" : (t + i) % 3 == 1 ? "en-US" : "xx-NONE");
                _ = loc.Get("hello");
                _ = loc.Format("hello", i);
                _ = loc.TryGet("missing.key", out _);
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Contains(loc.AvailableLanguages, l => l.Code == "zh-CN");
        Assert.Contains(loc.AvailableLanguages, l => l.Code == "en-US");
        Assert.Equal(string.Empty, loc.Get(null!));
        Assert.Equal(string.Empty, loc.Format(null!, 1));
    }

    [Fact]
    public async Task InputFuzzing_NullEmptyAndEdgeCaseInputs_DoNotThrowNullReference()
    {
        using var tmp = new TempDir();
        var logDir = Path.Combine(tmp.Path, "logs");
        using var diag = new DiagnosticsService(logDir, setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();

        using var rem = new ReminderService(tmp.Path, bus, diag.CreateZoneLogger("Reminders"));
        await rem.InitializeAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => rem.AddAsync(null!, null!, DateTimeOffset.Now));
        var okRem = await rem.AddAsync("Valid", null!, DateTimeOffset.Now.AddHours(1));
        Assert.Equal(string.Empty, okRem.Description);

        var wp = new CustomWaypointSource(tmp.Path, logDir, diag.CreateZoneLogger("Wayfinder"));
        await wp.InitializeAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => wp.AddAsync(null!, @"C:\", "cat", "note"));
        await Assert.ThrowsAsync<ArgumentException>(() => wp.AddAsync("title", null!, "cat", "note"));
        var okWp = await wp.AddAsync("Title", @"C:\", "", null!);
        Assert.Equal(string.Empty, okWp.GuideNote);

        var wf = new WayfinderService(tmp.Path, logDir, cfg, bus, diag.CreateZoneLogger("Wayfinder"));
        await Assert.ThrowsAsync<ArgumentException>(() => wf.AddIndexRootAsync(null!, null!));
        var root = await wf.AddIndexRootAsync("", @"C:\");
        Assert.Equal(@"C:\", root.DisplayName);
        Assert.False(wf.RevealInExplorer(null!));

        var entry = new WayfinderEntry { Title = "Notes", Category = "Work", Keywords = new() { "project" } };
        Assert.True(WayfinderScoring.Score(entry, "notes\tproject") > 0);

        await Assert.ThrowsAsync<ArgumentException>(() => diag.ExportDiagnosticsReportAsync(""));
    }

    [Fact]
    public async Task WayfinderModule_ReminderBurstCoalescing_ConvergesToFinalState()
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

        var reminders = services.GetRequiredService<IReminderService>();
        var wayfinder = services.GetRequiredService<IWayfinderService>();

        var survivingIds = new List<string>();
        for (int i = 0; i < 80; i++)
        {
            var r = await reminders.AddAsync($"BurstItem-{i}", "", DateTimeOffset.Now.AddHours(1));
            if (i % 2 == 0)
            {
                await reminders.DeleteAsync(r.Id);
            }
            else
            {
                survivingIds.Add("reminder:" + r.Id);
            }
        }

        // Wait briefly for coalesced background refresh to settle
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            var hits = wayfinder.Search("BurstItem", WayfinderEntryKind.Reminder, limit: 200);
            var hitIds = hits.Select(h => h.Id).OrderBy(x => x).ToArray();
            var expected = survivingIds.OrderBy(x => x).ToArray();
            if (hitIds.SequenceEqual(expected))
            {
                await manager.ShutdownAllAsync();
                return;
            }
            await Task.Delay(50);
        }

        var finalHits = wayfinder.Search("BurstItem", WayfinderEntryKind.Reminder, limit: 200);
        await manager.ShutdownAllAsync();
        Assert.Equal(survivingIds.OrderBy(x => x), finalHits.Select(h => h.Id).OrderBy(x => x));
    }

    private sealed class ConcurrencyProbeModule : IWorkspaceModule
    {
        private readonly ConcurrentBag<string> _violations;
        private int _activeCount;

        public ModuleDescriptor Descriptor { get; }

        public ConcurrencyProbeModule(string id, IReadOnlyList<string> deps, ConcurrentBag<string> violations, int order)
        {
            _violations = violations;
            Descriptor = new ModuleDescriptor
            {
                ModuleId = id,
                DisplayName = id,
                Version = "0.1.0-rc",
                Category = ModuleCategory.System,
                DefaultOrder = order,
                Dependencies = deps
            };
        }

        public void ConfigureServices(IServiceRegistry services, IModuleContext context) { }
        public Task InitializeAsync(IModuleContext context, CancellationToken ct = default) => Task.CompletedTask;

        public async Task StartAsync(IModuleContext context, CancellationToken ct = default)
        {
            var count = Interlocked.Increment(ref _activeCount);
            if (count > 1) _violations.Add($"{Descriptor.ModuleId}: concurrent StartAsync detected (_activeCount={count})");
            await Task.Delay(10, ct).ConfigureAwait(false);
        }

        public async Task StopAsync(IModuleContext context, CancellationToken ct = default)
        {
            await Task.Delay(5, ct).ConfigureAwait(false);
            var count = Interlocked.Decrement(ref _activeCount);
            if (count < 0) _violations.Add($"{Descriptor.ModuleId}: unmatched StopAsync detected (_activeCount={count})");
        }

        public Task ShutdownAsync(IModuleContext context, CancellationToken ct = default) => Task.CompletedTask;
        public Task<ModuleHealthReport> CheckHealthAsync(CancellationToken ct = default) =>
            Task.FromResult(new ModuleHealthReport { ModuleId = Descriptor.ModuleId, Status = HealthStatus.Healthy, Summary = "ok" });
    }

    private static void CopyPackage(string srcDir, string destDir, string dllName)
    {
        Assert.True(Directory.Exists(srcDir), $"Build output missing: {srcDir}");
        Directory.CreateDirectory(destDir);
        foreach (var file in new[] { dllName, "plugin.json" })
        {
            File.Copy(Path.Combine(srcDir, file), Path.Combine(destDir, file), overwrite: true);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "CompassDesk.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new DirectoryNotFoundException("CompassDesk.sln not found.");
    }
}
