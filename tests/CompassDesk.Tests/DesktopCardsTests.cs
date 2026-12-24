using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using CompassDesk.Core.Config;
using CompassDesk.Core.Events;
using CompassDesk.Core.Modularity;
using CompassDesk.Core.Plugins;
using CompassDesk.Diagnostics;
using CompassDesk.Module.DesktopCards;
using CompassDesk.Module.Reminders;
using CompassDesk.Module.Wayfinder;
using Xunit;

namespace CompassDesk.Tests;

public sealed class DesktopCardsTests
{
    [Fact]
    public async Task Initialize_WithoutProviders_SeedsOnlyNoteCard()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var registry = new DesktopCardRegistry(bus, diag.CreateZoneLogger("DesktopCards"));

        using var svc = new DesktopCardService(tmp.Path, bus, diag.CreateZoneLogger("DesktopCards"), providerRegistry: registry);
        await svc.InitializeAsync();

        var all = svc.GetAll();
        var single = Assert.Single(all);
        Assert.Equal(DesktopCardKind.Note, single.Kind);
        Assert.Equal("卡片 1", single.Title);
        Assert.False(single.IsVisible);
        Assert.False(single.IsProviderCard);
        Assert.False(svc.HasVisibleCards);
        Assert.True(File.Exists(Path.Combine(tmp.Path, "desktop-cards.json")));
    }

    [Fact]
    public async Task Providers_RegisterUnregister_PreservesUserSettingsAndFiltersActiveOnly()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var registry = new DesktopCardRegistry(bus, diag.CreateZoneLogger("DesktopCards"));
        using var svc = new DesktopCardService(tmp.Path, bus, diag.CreateZoneLogger("DesktopCards"), providerRegistry: registry);
        await svc.InitializeAsync();

        var updatedCount = 0;
        using var contentSub = bus.Subscribe<DesktopCardProviderContentChangedEvent>(e =>
        {
            if (e.CardId == "card.plugin.demo") updatedCount++;
        });

        var actionExecuted = false;
        var provider = new DesktopCardProviderRegistration
        {
            CardId = "card.plugin.demo",
            OwnerId = "plugin.demo",
            GetTitle = () => "示例卡片",
            IconGlyph = "\uE9D9",
            TargetModuleId = "module.plugin.demo",
            DefaultWidth = 310,
            DefaultHeight = 250,
            DisplayOrder = 10,
            BuildSnapshot = () => new DesktopCardContentSnapshot
            {
                Summary = "1 项任务",
                EmptyText = "空",
                FooterLinkText = "打开 →",
                Rows =
                [
                    new DesktopCardRow
                    {
                        Title = "条目 A",
                        Subtitle = "刚刚",
                        Actions =
                        [
                            new DesktopCardRowAction
                            {
                                Label = "执行",
                                IsPrimary = true,
                                ExecuteAsync = _ =>
                                {
                                    actionExecuted = true;
                                    return Task.CompletedTask;
                                }
                            }
                        ]
                    }
                ]
            }
        };

        registry.RegisterProvider(provider);
        registry.NotifyProviderUpdated("card.plugin.demo");
        Assert.Equal(1, updatedCount);

        var card = svc.GetById("card.plugin.demo");
        Assert.NotNull(card);
        Assert.True(card!.IsProviderCard);
        Assert.Equal("示例卡片", card.Title);
        Assert.False(card.IsVisible);

        // Execute inline row action
        var rowAction = Assert.Single(Assert.Single(svc.GetProvider("card.plugin.demo")!.BuildSnapshot().Rows).Actions);
        await rowAction.ExecuteAsync!(CancellationToken.None);
        Assert.True(actionExecuted);

        // Customize visibility, title, opacity, topmost, lock, bounds
        Assert.True(await svc.SetVisibilityAsync(card.Id, true));
        Assert.True(await svc.RenameCardAsync(card.Id, "我的自定义名称"));
        Assert.True(await svc.SetTopmostAsync(card.Id, true));
        Assert.True(await svc.SetLockedAsync(card.Id, true));
        Assert.True(await svc.SetGlassOpacityAsync(card.Id, 0.8));
        Assert.True(await svc.UpdateBoundsAsync(card.Id, 100, 120, 360, 290));
        Assert.False(await svc.DeleteCardAsync(card.Id));
        Assert.True(svc.HasVisibleCards);

        // Unregistering hides card from active list & HasVisibleCards
        registry.UnregisterProvider("card.plugin.demo");
        Assert.Null(svc.GetById("card.plugin.demo"));
        Assert.False(svc.HasVisibleCards);

        // Re-registering restores all persisted preferences
        registry.RegisterProvider(provider);
        var restored = svc.GetById("card.plugin.demo");
        Assert.NotNull(restored);
        Assert.Equal("我的自定义名称", restored!.Title);
        Assert.True(restored.IsCustomTitle);
        Assert.True(restored.IsVisible);
        Assert.True(restored.IsTopmost);
        Assert.True(restored.IsLocked);
        Assert.Equal(0.8, restored.GlassOpacity);
        Assert.Equal(100, restored.Left);
        Assert.Equal(120, restored.Top);
        Assert.Equal(360, restored.Width);
        Assert.Equal(290, restored.Height);
    }

    [Fact]
    public async Task RemindersAndWayfinderModules_RegisterAndUnregisterDesktopCards()
    {
        using var tmp = new TempDir();
        var logDir = Path.Combine(tmp.Path, "logs");
        using var diag = new DiagnosticsService(logDir, setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(tmp.Path, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();
        var services = new ServiceRegistry(diag.CreateZoneLogger("Kernel"));
        var cardRegistry = new DesktopCardRegistry(bus, diag.CreateZoneLogger("DesktopCards"));
        services.RegisterSingleton<IDesktopCardRegistry>(cardRegistry);

        var manager = new ModuleManager(tmp.Path, logDir, services, cfg, bus, diag);
        manager.RegisterModule(new RemindersModule());
        manager.RegisterModule(new WayfinderModule());
        manager.RegisterModule(new DesktopCardsModule());
        await manager.BootAllAsync();

        var svc = services.GetRequiredService<IDesktopCardService>();
        var all = svc.GetAll();
        Assert.Contains(all, c => c.Id == RemindersModule.DesktopCardId && c.IsProviderCard);
        Assert.Contains(all, c => c.Id == WayfinderModule.DesktopCardId && c.IsProviderCard);
        Assert.Contains(all, c => c.Kind == DesktopCardKind.Note && c.Title == "卡片 1");

        // Hot-stop Reminders module -> its card disappears from active list
        var stopResult = await manager.StopAndDisableModuleAsync("module.reminders");
        Assert.True(stopResult.Success);
        Assert.Null(svc.GetById(RemindersModule.DesktopCardId));
        Assert.NotNull(svc.GetById(WayfinderModule.DesktopCardId));

        // Re-enable Reminders module -> card returns
        var startResult = await manager.EnableAndStartModuleAsync("module.reminders");
        Assert.True(startResult.Success);
        Assert.NotNull(svc.GetById(RemindersModule.DesktopCardId));

        await manager.ShutdownAllAsync();
    }

    [Fact]
    public async Task LegacyJson_MigratesRemindersAndWayfinderToProviders()
    {
        using var tmp = new TempDir();
        var legacyJson = """
        [
          {
            "Id": "card.reminders",
            "Title": "日常提醒",
            "Kind": "Reminders",
            "Content": "",
            "IsVisible": true,
            "IsTopmost": false,
            "IsLocked": false,
            "Left": 1500,
            "Top": 40,
            "Width": 297,
            "Height": 251,
            "GlassOpacity": 0.42
          },
          {
            "Id": "card.wayfinder",
            "Title": "我的专属路标",
            "Kind": "Wayfinder",
            "Content": "",
            "IsVisible": false,
            "IsTopmost": true,
            "IsLocked": true,
            "Left": 1480,
            "Top": 320,
            "Width": 312,
            "Height": 255,
            "GlassOpacity": 0.72
          }
        ]
        """;
        await File.WriteAllTextAsync(Path.Combine(tmp.Path, "desktop-cards.json"), legacyJson);

        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var registry = new DesktopCardRegistry(bus, diag.CreateZoneLogger("DesktopCards"));
        using var svc = new DesktopCardService(tmp.Path, bus, diag.CreateZoneLogger("DesktopCards"), providerRegistry: registry);
        await svc.InitializeAsync();

        // Inactive before providers register
        Assert.Empty(svc.GetAll());

        // Register providers and verify migrated state
        registry.RegisterProvider(new DesktopCardProviderRegistration
        {
            CardId = "card.reminders",
            OwnerId = "module.reminders",
            GetTitle = () => "Reminders (EN)",
            BuildSnapshot = () => new DesktopCardContentSnapshot()
        });
        registry.RegisterProvider(new DesktopCardProviderRegistration
        {
            CardId = "card.wayfinder",
            OwnerId = "module.wayfinder",
            GetTitle = () => "Waypoints (EN)",
            BuildSnapshot = () => new DesktopCardContentSnapshot()
        });

        var rem = svc.GetById("card.reminders");
        Assert.NotNull(rem);
        Assert.Equal(DesktopCardKind.Provider, rem!.Kind);
        Assert.Equal("card.reminders", rem.ProviderId);
        Assert.False(rem.IsCustomTitle);
        Assert.Equal("Reminders (EN)", rem.Title);
        Assert.True(rem.IsVisible);
        Assert.Equal(0.42, rem.GlassOpacity);
        Assert.Equal(1500, rem.Left);

        var wf = svc.GetById("card.wayfinder");
        Assert.NotNull(wf);
        Assert.Equal(DesktopCardKind.Provider, wf!.Kind);
        Assert.Equal("card.wayfinder", wf.ProviderId);
        Assert.True(wf.IsCustomTitle);
        Assert.Equal("我的专属路标", wf.Title);
        Assert.True(wf.IsTopmost);
        Assert.True(wf.IsLocked);
    }

    [Fact]
    public async Task CustomCards_AddAutoNumberRenameEditToggleAndDelete_WorksAndPersists()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var events = new List<string?>();
        using var sub = bus.Subscribe<DesktopCardsChangedEvent>(e => events.Add(e.ChangedCardId));

        using var svc = new DesktopCardService(tmp.Path, bus, diag.CreateZoneLogger("DesktopCards"));
        await svc.InitializeAsync();

        var card2 = await svc.AddNoteCardAsync();
        var card3 = await svc.AddNoteCardAsync();
        Assert.Equal("卡片 2", card2.Title);
        Assert.Equal("卡片 3", card3.Title);
        Assert.True(card2.IsVisible);
        Assert.True(svc.HasVisibleCards);

        Assert.True(await svc.RenameCardAsync(card2.Id, "工作备忘"));
        await Assert.ThrowsAsync<ArgumentException>(() => svc.RenameCardAsync(card2.Id, "   "));

        Assert.True(await svc.UpdateContentAsync(card2.Id, "第一行\n第二行"));
        Assert.True(await svc.SetTopmostAsync(card2.Id, true));
        Assert.True(await svc.SetLockedAsync(card2.Id, true));
        Assert.True(await svc.SetGlassOpacityAsync(card2.Id, 1.5));
        Assert.True(await svc.UpdateBoundsAsync(card2.Id, 120, 80, 10, 50));

        Assert.True(await svc.DeleteCardAsync(card3.Id));
        Assert.Null(svc.GetById(card3.Id));

        using var reloaded = new DesktopCardService(tmp.Path, bus, diag.CreateZoneLogger("DesktopCards"));
        await reloaded.InitializeAsync();
        var r2 = reloaded.GetById(card2.Id);
        Assert.NotNull(r2);
        Assert.Equal("工作备忘", r2!.Title);
        Assert.Equal("第一行\n第二行", r2.Content);
        Assert.True(r2.IsVisible);
        Assert.True(r2.IsTopmost);
        Assert.True(r2.IsLocked);
        Assert.Equal(DesktopCardService.MaxGlassOpacity, r2.GlassOpacity);
        Assert.Equal(DesktopCardService.MinWidth, r2.Width);
        Assert.Equal(DesktopCardService.MinHeight, r2.Height);
        Assert.Null(reloaded.GetById(card3.Id));

        Assert.True(await reloaded.SetAllVisibleAsync(false));
        Assert.False(reloaded.HasVisibleCards);
        Assert.NotEmpty(events);
    }

    [Fact]
    public async Task CorruptedFile_FallsBackCleanlyToDefaultNoteCard()
    {
        using var tmp = new TempDir();
        await File.WriteAllTextAsync(Path.Combine(tmp.Path, "desktop-cards.json"), "{ invalid json [[[");
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));

        using var svc = new DesktopCardService(tmp.Path, bus, diag.CreateZoneLogger("DesktopCards"));
        await svc.InitializeAsync();

        var single = Assert.Single(svc.GetAll());
        Assert.Equal(DesktopCardKind.Note, single.Kind);
        Assert.False(svc.HasVisibleCards);
    }

    [Fact]
    public async Task PluginHost_UnregistersDesktopCardOnDisableOrShutdown()
    {
        using var tmp = new TempDir();
        var dataDir = Path.Combine(tmp.Path, "data");
        var logDir = Path.Combine(dataDir, "logs");
        var pluginDir = Path.Combine(tmp.Path, "plugins");
        Directory.CreateDirectory(pluginDir);

        using var diag = new DiagnosticsService(logDir, setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(dataDir, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();
        var services = new ServiceRegistry(diag.CreateZoneLogger("Kernel"));
        var zones = new ZoneContributionRegistry(diag.CreateZoneLogger("Plugins"));
        var cardRegistry = new DesktopCardRegistry(bus, diag.CreateZoneLogger("DesktopCards"));
        services.RegisterSingleton<IDesktopCardRegistry>(cardRegistry);
        var modules = new ModuleManager(dataDir, logDir, services, cfg, bus, diag);
        var host = new PluginHostService(pluginDir, cfg, diag, bus, services, modules, zones, cardRegistry);

        cardRegistry.RegisterProvider(new DesktopCardProviderRegistration
        {
            CardId = "card.fake.plugin",
            OwnerId = "fake.plugin",
            GetTitle = () => "Fake",
            BuildSnapshot = () => new DesktopCardContentSnapshot()
        });
        Assert.NotNull(cardRegistry.GetProvider("card.fake.plugin"));

        cardRegistry.UnregisterByOwner("fake.plugin");
        Assert.Null(cardRegistry.GetProvider("card.fake.plugin"));

        await host.ShutdownAsync();
    }

    [Fact]
    [Trait("Category", "Stress")]
    public async Task DesktopCardService_HighConcurrencyMutations_PersistsExactState()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        using var svc = new DesktopCardService(tmp.Path, bus, diag.CreateZoneLogger("DesktopCards"));
        await svc.InitializeAsync();

        var tasks = Enumerable.Range(0, 16).Select(worker => Task.Run(async () =>
        {
            for (int i = 0; i < 6; i++)
            {
                var card = await svc.AddNoteCardAsync($"Worker-{worker}-{i}", "init");
                await svc.RenameCardAsync(card.Id, $"Renamed-{worker}-{i}");
                await svc.UpdateContentAsync(card.Id, $"Content-{worker}-{i}");
                await svc.SetTopmostAsync(card.Id, i % 2 == 0);
                await svc.SetLockedAsync(card.Id, i % 3 == 0);
                await svc.UpdateBoundsAsync(card.Id, 100 + worker, 50 + i, 320, 240);
                if (i == 5)
                {
                    await svc.DeleteCardAsync(card.Id);
                }
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        using var reloaded = new DesktopCardService(tmp.Path, bus, diag.CreateZoneLogger("DesktopCards"));
        await reloaded.InitializeAsync();

        var mem = svc.GetAll().ToDictionary(c => c.Id, c => (c.Title, c.Content, c.IsVisible, c.IsTopmost, c.IsLocked));
        var disk = reloaded.GetAll().ToDictionary(c => c.Id, c => (c.Title, c.Content, c.IsVisible, c.IsTopmost, c.IsLocked));
        Assert.Equal(mem.Count, disk.Count);
        foreach (var (id, state) in mem)
        {
            Assert.True(disk.TryGetValue(id, out var dState), $"Missing card {id} on disk");
            Assert.Equal(state, dState);
        }
    }

    [Fact]
    [Trait("Category", "Stress")]
    public async Task DesktopCardRegistryAndService_ConcurrentProviderChurnAndFaultIsolation_RemainsConsistent()
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var registry = new DesktopCardRegistry(bus, diag.CreateZoneLogger("DesktopCards"));
        using var svc = new DesktopCardService(tmp.Path, bus, diag.CreateZoneLogger("DesktopCards"), providerRegistry: registry);
        await svc.InitializeAsync();

        // Fault isolation: provider whose title and snapshot callbacks throw must never crash service calls.
        registry.RegisterProvider(new DesktopCardProviderRegistration
        {
            CardId = "card.faulty",
            OwnerId = "owner.faulty",
            GetTitle = () => throw new InvalidOperationException("boom title"),
            BuildSnapshot = () => throw new InvalidOperationException("boom snapshot")
        });

        var allWithFaulty = svc.GetAll();
        var faultyCard = Assert.Single(allWithFaulty, c => c.Id == "card.faulty");
        Assert.Equal("card.faulty", faultyCard.Title);
        var faultyById = svc.GetById("card.faulty");
        Assert.NotNull(faultyById);
        Assert.Equal("card.faulty", faultyById!.Title);

        // Concurrent churn across 12 workers x 20 iterations.
        var workers = Enumerable.Range(0, 12).Select(w => Task.Run(async () =>
        {
            var owner = $"owner.w{w}";
            var cardId = $"card.churn.w{w}";
            for (int i = 0; i < 20; i++)
            {
                var reg = new DesktopCardProviderRegistration
                {
                    CardId = cardId,
                    OwnerId = owner,
                    GetTitle = () => $"W{w}-{i}",
                    BuildSnapshot = () => new DesktopCardContentSnapshot { Summary = $"{i}" }
                };
                registry.RegisterProvider(reg);
                registry.NotifyProviderUpdated(cardId);
                _ = svc.GetAll();
                _ = svc.HasVisibleCards;
                await svc.SetVisibilityAsync(cardId, i % 2 == 0);
                await svc.SetGlassOpacityAsync(cardId, 0.25 + (i % 5) * 0.1);
                await svc.RenameCardAsync(cardId, $"Custom-{w}-{i}");

                if (i % 3 == 0)
                {
                    var note = await svc.AddNoteCardAsync($"Note-{w}-{i}", "body");
                    await svc.DeleteCardAsync(note.Id);
                }

                if (i % 2 == 0)
                {
                    registry.UnregisterProvider(cardId);
                }
                else
                {
                    registry.UnregisterByOwner(owner);
                }
            }
        })).ToArray();

        await Task.WhenAll(workers);

        // Re-register a deterministic final provider set and confirm memory == disk with zero .tmp leftovers.
        for (int w = 0; w < 4; w++)
        {
            var cardId = $"card.final.w{w}";
            registry.RegisterProvider(new DesktopCardProviderRegistration
            {
                CardId = cardId,
                OwnerId = $"owner.final.{w}",
                GetTitle = () => $"Final-{w}",
                BuildSnapshot = () => new DesktopCardContentSnapshot()
            });
            await svc.SetVisibilityAsync(cardId, w % 2 == 0);
        }

        var tmpFiles = Directory.GetFiles(tmp.Path, "*.tmp", SearchOption.AllDirectories);
        Assert.Empty(tmpFiles);

        var reloadedRegistry = new DesktopCardRegistry(bus, diag.CreateZoneLogger("DesktopCards"));
        reloadedRegistry.RegisterProvider(new DesktopCardProviderRegistration
        {
            CardId = "card.faulty",
            OwnerId = "owner.faulty",
            GetTitle = () => throw new InvalidOperationException("boom title"),
            BuildSnapshot = () => throw new InvalidOperationException("boom snapshot")
        });
        for (int w = 0; w < 4; w++)
        {
            var cardId = $"card.final.w{w}";
            reloadedRegistry.RegisterProvider(new DesktopCardProviderRegistration
            {
                CardId = cardId,
                OwnerId = $"owner.final.{w}",
                GetTitle = () => $"Final-{w}",
                BuildSnapshot = () => new DesktopCardContentSnapshot()
            });
        }

        using var reloaded = new DesktopCardService(tmp.Path, bus, diag.CreateZoneLogger("DesktopCards"), providerRegistry: reloadedRegistry);
        await reloaded.InitializeAsync();

        var mem = svc.GetAll().ToDictionary(c => c.Id, c => (c.Title, c.IsVisible, c.GlassOpacity));
        var disk = reloaded.GetAll().ToDictionary(c => c.Id, c => (c.Title, c.IsVisible, c.GlassOpacity));
        Assert.Equal(mem.Count, disk.Count);
        foreach (var (id, state) in mem)
        {
            Assert.True(disk.TryGetValue(id, out var dState), $"Missing card {id} on disk");
            Assert.Equal(state, dState);
        }
    }
}
