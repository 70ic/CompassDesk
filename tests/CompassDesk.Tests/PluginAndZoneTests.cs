using System.Reflection;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Storage;
using CompassDesk.Contracts.Models;
using CompassDesk.Core.Config;
using CompassDesk.Core.Events;
using CompassDesk.Core.Modularity;
using CompassDesk.Core.Plugins;
using CompassDesk.Diagnostics;
using Xunit;

namespace CompassDesk.Tests;

public sealed class PluginAndZoneTests
{
    private static readonly string Configuration =
        typeof(PluginAndZoneTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration;

    [Theory]
    [InlineData("valid.plugin", "../elsewhere.dll")]
    [InlineData("valid.plugin", @"..\elsewhere.dll")]
    [InlineData("valid.plugin", @"C:\other.dll")]
    [InlineData("valid.plugin", "package.exe")]
    [InlineData("..", "package.dll")]
    [InlineData("invalid.", "package.dll")]
    public async Task InvalidPackageNames_AreRejectedDuringDiscovery(string pluginId, string fileName)
    {
        using var tmp = new TempDir();
        using var diag = new DiagnosticsService(Path.Combine(tmp.Path, "logs"), setAsGlobalLogger: false);
        var bus = new InProcessEventBus(Serilog.Log.Logger);
        var cfg = new WorkspaceConfigService(tmp.Path, bus, Serilog.Log.Logger);
        var services = new ServiceRegistry(Serilog.Log.Logger);
        var modules = new ModuleManager(tmp.Path, diag.LogDirectory, services, cfg, bus, diag);
        var root = Path.Combine(tmp.Path, "packages");
        var host = new PluginHostService(root, cfg, diag, bus, services, modules, new ZoneContributionRegistry(Serilog.Log.Logger));
        await JsonFileStore.SaveAsync(Path.Combine(root, "sample", "plugin.json"),
            new PluginManifest { Id = pluginId, EntryAssembly = fileName });
        await host.LoadUserExtensionsAsync();
        var package = Assert.Single(host.Plugins);
        Assert.Equal(PluginLoadState.Failed, package.State);
        Assert.Equal("invalid.sample", package.Manifest.Id);
        Assert.Empty(modules.GetAllModules());
        await host.ShutdownAsync();
    }

    [Fact]
    public async Task ThreeStageLoader_LoadsBuiltInModulesAndQuickGuideFromPlugins_SupportsCrossModuleAndDegradation()
    {
        using var tmp = new TempDir();
        var dataDir = Path.Combine(tmp.Path, "data");
        var logDir = Path.Combine(dataDir, "logs");
        var pluginDir = Path.Combine(tmp.Path, "plugins");
        Directory.CreateDirectory(pluginDir);

        var repoRoot = FindRepoRoot();

        // 复制 3 个官方本体模块 (BuiltInModule) 到临时 plugins/
        CopyPackage(
            Path.Combine(repoRoot, "src", "Modules", "CompassDesk.Module.Wayfinder", "bin", Configuration, "net8.0"),
            Path.Combine(pluginDir, "CompassDesk.Module.Wayfinder"),
            "CompassDesk.Module.Wayfinder.dll");
        CopyPackage(
            Path.Combine(repoRoot, "src", "Modules", "CompassDesk.Module.Reminders", "bin", Configuration, "net8.0"),
            Path.Combine(pluginDir, "CompassDesk.Module.Reminders"),
            "CompassDesk.Module.Reminders.dll");
        CopyPackage(
            Path.Combine(repoRoot, "src", "Modules", "CompassDesk.Module.Focus", "bin", Configuration, "net8.0"),
            Path.Combine(pluginDir, "CompassDesk.Module.Focus"),
            "CompassDesk.Module.Focus.dll");

        // 复制示例用户插件 (UserPlugin)
        CopyPackage(
            Path.Combine(repoRoot, "plugins", "CompassDesk.Plugin.QuickGuide", "bin", Configuration, "net8.0"),
            Path.Combine(pluginDir, "QuickGuide"),
            "CompassDesk.Plugin.QuickGuide.dll");

        // 创建一个损坏的用户插件目录验证故障隔离
        var brokenDir = Path.Combine(pluginDir, "Broken");
        Directory.CreateDirectory(brokenDir);
        await File.WriteAllTextAsync(Path.Combine(brokenDir, "plugin.json"), "{ invalid json");

        using var diag = new DiagnosticsService(logDir, minimumLevel: "Information", setAsGlobalLogger: false);
        var bus = new InProcessEventBus(diag.CreateZoneLogger("EventBus"));
        var cfg = new WorkspaceConfigService(dataDir, bus, diag.CreateZoneLogger("Config"));
        await cfg.LoadAsync();

        var services = new ServiceRegistry(diag.CreateZoneLogger("Kernel"));
        var contributions = new ZoneContributionRegistry(diag.CreateZoneLogger("Plugins"));
        var modules = new ModuleManager(dataDir, logDir, services, cfg, bus, diag);
        var host = new PluginHostService(pluginDir, cfg, diag, bus, services, modules, contributions);

        // Stage 2: 动态加载官方本体模块并启动
        await host.LoadBuiltInModulesAsync();
        await modules.BootPendingModulesAsync();

        Assert.True(modules.IsModuleRunning("module.wayfinder"));
        Assert.True(modules.IsModuleRunning("module.reminders"));
        Assert.True(modules.IsModuleRunning("module.focus"));
        Assert.Equal(3, host.Plugins.Count(p => p.Tier == PluginTier.BuiltInModule && p.State == PluginLoadState.Loaded));

        // Stage 3: 动态加载用户扩展
        await host.LoadUserExtensionsAsync();

        var loadedPlugin = host.Plugins.FirstOrDefault(p => p.Manifest.Id == "compassdesk.plugin.quickguide");
        Assert.NotNull(loadedPlugin);
        Assert.Equal(PluginTier.UserPlugin, loadedPlugin.Tier);
        Assert.Equal(PluginLoadState.Loaded, loadedPlugin.State);
        Assert.Equal("0.1.0-rc", loadedPlugin.Manifest.Version);
        Assert.Equal(1, loadedPlugin.ContributedSourceCount);
        Assert.Equal(1, loadedPlugin.ContributedZoneCount);

        var brokenPlugin = host.Plugins.FirstOrDefault(p => p.DirectoryPath == brokenDir);
        Assert.NotNull(brokenPlugin);
        Assert.Equal(PluginLoadState.Failed, brokenPlugin.State);

        var pluginContributions = contributions.GetContributions();
        Assert.Single(pluginContributions);

        // 1) 当 module.reminders 运行中，插件跨模块创建提醒成功
        var reminders = services.GetRequiredService<IReminderService>();
        var beforeCount = reminders.GetAll().Count;
        var addRemAction = pluginContributions[0].Actions.First(a => a.ActionId == "quickguide.add-maintenance-reminder");
        var okMsg = await addRemAction.ExecuteAsync(CancellationToken.None);
        Assert.Contains("已成功创建提醒", okMsg);
        Assert.Equal(beforeCount + 1, reminders.GetAll().Count);

        // 2) 热重载 Stage 3 用户扩展不会中断 Stage 2 官方本体模块
        var duplicate = Path.Combine(pluginDir, "Duplicate");
        CopyPackage(Path.Combine(pluginDir, "CompassDesk.Module.Focus"), duplicate, "CompassDesk.Module.Focus.dll");
        var manifestPath = Path.Combine(duplicate, "plugin.json");
        var manifest = (await JsonFileStore.LoadAsync<PluginManifest>(manifestPath))!;
        manifest.Id = "user.duplicate";
        manifest.Tier = PluginTier.UserModule;
        await JsonFileStore.SaveAsync(manifestPath, manifest);
        await Task.WhenAll(host.ReloadAllAsync(), host.ReloadAllAsync());
        Assert.Equal(PluginLoadState.Failed, host.Plugins.Single(p => p.Manifest.Id == manifest.Id).State);
        Assert.Single(contributions.GetContributions());
        Assert.True(modules.IsModuleRunning("module.wayfinder"));
        Assert.True(modules.IsModuleRunning("module.reminders"));
        Assert.True(modules.IsModuleRunning("module.focus"));

        // 3) 当 module.reminders 热停用后，插件安全降级不抛异常
        var stopRes = await modules.StopAndDisableModuleAsync("module.reminders");
        Assert.True(stopRes.Success);
        var pluginContribsAfterReload = contributions.GetContributions();
        var degradedMsg = await pluginContribsAfterReload[0].Actions
            .First(a => a.ActionId == "quickguide.add-maintenance-reminder")
            .ExecuteAsync(CancellationToken.None);
        Assert.Contains("已安全降级", degradedMsg);

        // 4) 验证 Serilog 记录了 PluginId
        var emitLogAction = pluginContribsAfterReload[0].Actions.First(a => a.ActionId == "quickguide.emit-test-log");
        var msg = await emitLogAction.ExecuteAsync(CancellationToken.None);
        Assert.Contains("日志排查", msg);
        Assert.Contains(diag.GetRecentLogs(), e => e.PluginId == "compassdesk.plugin.quickguide");

        await modules.ShutdownAllAsync();
        await host.ShutdownAsync();
    }

    private static void CopyPackage(string srcDir, string destDir, string dllName)
    {
        Assert.True(Directory.Exists(srcDir), $"未找到编译目录: {srcDir}");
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
        return dir?.FullName ?? throw new DirectoryNotFoundException("未找到 CompassDesk.sln 根目录。");
    }
}
