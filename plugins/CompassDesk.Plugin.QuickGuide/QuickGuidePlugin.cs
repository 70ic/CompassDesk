using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;
using Serilog;

namespace CompassDesk.Plugin.QuickGuide;

/// <summary>
/// 官方示例插件 (v0.2.0)：演示外部插件如何注入指路源、跨模块调用 Reminders 并安全降级。
/// </summary>
public sealed class QuickGuidePlugin : IPlugin
{
    public string Id => "compassdesk.plugin.quickguide";
    public string Name => "系统快捷指路示例插件";
    public string Version => "0.2.0";
    public string Author => "CompassDesk Team";
    public string Description => "示范外部插件如何通过模块化内核动态发现服务（Wayfinder/Reminders）、支持模块停用安全降级并接入 Serilog 日志排查。";

    private ILogger? _logger;
    private ZoneContribution? _contribution;
    private SystemPathsWayfinderSource? _source;

    public Task InitializeAsync(IPluginContext context, CancellationToken ct = default)
    {
        _logger = context.Logger;
        _logger.Information("正在初始化 QuickGuidePlugin v{Version} (宿主版本={HostVersion}) ...", Version, context.HostVersion);

        var paths = BuildSystemRoutes();
        _source = new SystemPathsWayfinderSource(Id, "系统快捷指路(插件)", paths);
        if (context.WayfinderRegistry is not null)
        {
            context.WayfinderRegistry.RegisterSource(_source);
        }
        else
        {
            _logger.Warning("未检测到 IWayfinderRegistry（索引与指路模块可能未运行），已跳过指路源注入。");
        }

        _contribution = new ZoneContribution
        {
            ZoneId = "module.plugin.quickguide",
            PluginId = Id,
            Title = "系统快捷指路",
            Description = "由示例插件 v0.2.0 提供的常用 Windows 系统/开发目录导航卡片，并演示跨模块服务调用与安全降级。",
            IconGlyph = "🗺️",
            Items = BuildCardItems(paths),
            Actions = new List<PluginActionDescriptor>
            {
                new()
                {
                    ActionId = "quickguide.check-reachability",
                    Label = "刷新路径可达性检查",
                    Description = "重新检测每条系统快捷路径在当前电脑上是否存在并更新状态徽章。",
                    ExecuteAsync = _ =>
                    {
                        var updated = BuildCardItems(paths);
                        _contribution!.Items.Clear();
                        _contribution.Items.AddRange(updated);
                        var okCount = updated.Count(i => i.Badge == "可用");
                        _logger?.Information("QuickGuide 路径可达性检查完成: {Available}/{Total} 可用。", okCount, updated.Count);
                        return Task.FromResult($"检查完成：{okCount}/{updated.Count} 个系统路径当前可用。");
                    }
                },
                new()
                {
                    ActionId = "quickguide.add-maintenance-reminder",
                    Label = "添加系统维护提醒（跨模块）",
                    Description = "通过 IServiceLocator 与 IModuleManager 动态调用「日常提醒」模块；若模块已停用则安全降级。",
                    ExecuteAsync = async token =>
                    {
                        if (!context.Modules.IsModuleRunning("module.reminders") ||
                            !context.Services.TryGetService<IReminderService>(out var reminders) ||
                            reminders is null)
                        {
                            _logger?.Warning("跨模块调用已安全降级：module.reminders 当前未运行。");
                            return "日常提醒模块当前未运行，已安全降级；请先在「模块中心」启用该模块。";
                        }

                        var created = await reminders.AddAsync(
                            title: "检查电脑磁盘与 CompassDesk α0.2 日志",
                            description: "由 QuickGuidePlugin v0.2.0 通过跨模块服务发现自动创建的维护提醒。",
                            dueAt: DateTimeOffset.Now.AddHours(2),
                            repeatRule: ReminderRepeatRule.None,
                            priority: ReminderPriority.Normal,
                            tags: new[] { "插件", "维护" },
                            ct: token);

                        _logger?.Information("QuickGuidePlugin 已通过跨模块服务创建提醒: {Id} ({Title})", created.Id, created.Title);
                        return $"已成功创建提醒「{created.Title}」（到期：{created.DueAt:HH:mm}）。";
                    }
                },
                new()
                {
                    ActionId = "quickguide.emit-test-log",
                    Label = "写入插件排查测试日志",
                    Description = "通过插件专属 Serilog Logger 写入 Information 与 Debug 日志，便于在「日志排查」模块验证。",
                    ExecuteAsync = _ =>
                    {
                        _logger?.Information("来自插件 {PluginId} v{Version} 的测试排查日志 (Information)。", Id, Version);
                        _logger?.Debug("来自插件 {PluginId} v{Version} 的详细调试日志 (Debug)，将日志级别调至 Debug 可见。", Id, Version);
                        return Task.FromResult("已写入测试日志，请前往「日志排查」模块筛选 Plugin:compassdesk.plugin.quickguide 查看。");
                    }
                }
            }
        };

        context.ZoneContributions.RegisterContribution(_contribution);
        _logger.Information("QuickGuidePlugin v{Version} 初始化完成，已注册 {Count} 条系统指路条目。", Version, paths.Count);
        return Task.CompletedTask;
    }

    public Task ShutdownAsync(CancellationToken ct = default)
    {
        _logger?.Information("QuickGuidePlugin v{Version} 正在卸载。", Version);
        return Task.CompletedTask;
    }

    private static List<SystemRoute> BuildSystemRoutes()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(userProfile, "Downloads");
        var hostsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc");
        var pluginDir = Path.Combine(AppContext.BaseDirectory, "plugins");

        return new List<SystemRoute>
        {
            new("用户桌面", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "日常临时文件与快捷方式位置", new[] { "desktop", "桌面" }),
            new("我的文档", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "文档与软件默认资料目录", new[] { "documents", "文档" }),
            new("下载目录", downloads, "浏览器与工具下载的默认保存位置", new[] { "downloads", "下载" }),
            new("AppData Roaming", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "桌面应用配置、缓存与用户数据常用位置", new[] { "appdata", "roaming", "配置" }),
            new("Hosts 所在目录", hostsDir, "Windows hosts 文件路径，排查本地域名映射常用", new[] { "hosts", "dns", "网络", "etc" }),
            new("用户启动项目录", Environment.GetFolderPath(Environment.SpecialFolder.Startup), "放置快捷方式可实现开机自动启动", new[] { "startup", "开机启动" }),
            new("CompassDesk 插件目录", pluginDir, "放入包含 plugin.json 的子文件夹即可扩展插件", new[] { "plugin", "插件", "extensions" })
        };
    }

    private static List<PluginCardItem> BuildCardItems(List<SystemRoute> routes) =>
        routes.Select(r => new PluginCardItem
        {
            Title = r.Title,
            Detail = $"{r.Note}\n{r.Path}",
            Badge = !string.IsNullOrWhiteSpace(r.Path) && Directory.Exists(r.Path) ? "可用" : "缺失",
            TargetPath = r.Path
        }).ToList();

    private sealed record SystemRoute(string Title, string Path, string Note, string[] Keywords);

    private sealed class SystemPathsWayfinderSource : IWayfinderSource
    {
        private readonly List<SystemRoute> _routes;

        public string SourceId { get; }
        public string DisplayName { get; }

        public SystemPathsWayfinderSource(string pluginId, string displayName, List<SystemRoute> routes)
        {
            SourceId = $"plugin:{pluginId}";
            DisplayName = displayName;
            _routes = routes;
        }

        public Task<IReadOnlyList<WayfinderEntry>> GetEntriesAsync(CancellationToken ct = default)
        {
            var entries = _routes
                .Where(r => !string.IsNullOrWhiteSpace(r.Path))
                .Select(r => new WayfinderEntry
                {
                    Id = $"quickguide:{r.Title}",
                    Title = r.Title,
                    Subtitle = r.Path,
                    TargetPath = r.Path,
                    Kind = WayfinderEntryKind.PluginRoute,
                    Category = "系统快捷指路",
                    BreadcrumbGuide = string.Join(" › ", r.Path.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries)),
                    GuideNote = r.Note,
                    Keywords = r.Keywords.ToList(),
                    SourceId = SourceId,
                    SourceName = DisplayName
                })
                .ToList();

            return Task.FromResult<IReadOnlyList<WayfinderEntry>>(entries);
        }

        public bool CanExecute(WayfinderEntry entry) => false;

        public Task<bool> ExecuteAsync(WayfinderEntry entry, CancellationToken ct = default) => Task.FromResult(false);
    }
}
