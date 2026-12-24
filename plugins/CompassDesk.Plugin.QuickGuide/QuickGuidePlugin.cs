using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using Serilog;

namespace CompassDesk.Plugin.QuickGuide;

/// <summary>
/// Official sample plugin (v0.1.0-rc): demonstrates dynamic service discovery, safe degradation,
/// Serilog integration, and live localization via ILocalizationService + LanguageChangedEvent.
/// </summary>
public sealed class QuickGuidePlugin : IPlugin
{
    public string Id => "compassdesk.plugin.quickguide";
    public string Name => _localization?.Get("plugin.compassdesk.plugin.quickguide.name") ?? "系统快捷指路示例插件";
    public string Version => "0.1.0-rc";
    public string Author => "CompassDesk Team";
    public string Description => _localization?.Get("plugin.compassdesk.plugin.quickguide.desc")
        ?? "示范外部插件如何通过模块化内核动态发现服务（Wayfinder/Reminders）、支持模块停用安全降级并接入 Serilog 日志排查。";

    private ILogger? _logger;
    private IPluginContext? _context;
    private ILocalizationService? _localization;
    private IDisposable? _langSub;
    private ZoneContribution? _contribution;
    private SystemPathsWayfinderSource? _source;

    public Task InitializeAsync(IPluginContext context, CancellationToken ct = default)
    {
        _context = context;
        _logger = context.Logger;
        _localization = context.Services.GetService<ILocalizationService>();
        _logger.Information("正在初始化 QuickGuidePlugin v{Version} (宿主版本={HostVersion}) ...", Version, context.HostVersion);

        RegisterLocalizedContributionAndSource();

        _langSub = context.EventBus.Subscribe<LanguageChangedEvent>(_ =>
        {
            RegisterLocalizedContributionAndSource();
        });

        _logger.Information("QuickGuidePlugin v{Version} 初始化完成。", Version);
        return Task.CompletedTask;
    }

    public Task ShutdownAsync(CancellationToken ct = default)
    {
        _langSub?.Dispose();
        _langSub = null;
        _logger?.Information("QuickGuidePlugin v{Version} 正在卸载。", Version);
        return Task.CompletedTask;
    }

    private string T(string key, string fallback) =>
        _localization is not null && _localization.TryGet(key, out var val) ? val : fallback;

    private string F(string key, string fallback, params object[] args)
    {
        var template = T(key, fallback);
        return string.Format(template, args);
    }

    private void RegisterLocalizedContributionAndSource()
    {
        if (_context is null) return;

        var paths = BuildSystemRoutes();
        var sourceName = T("quickguide.sourceName", "系统快捷指路(插件)");
        var category = T("quickguide.category", "系统快捷指路");

        if (_context.WayfinderRegistry is not null)
        {
            if (_source is not null)
            {
                _context.WayfinderRegistry.UnregisterSource(_source.SourceId);
            }
            _source = new SystemPathsWayfinderSource(Id, sourceName, category, paths);
            _context.WayfinderRegistry.RegisterSource(_source);
        }
        else
        {
            _logger?.Warning("未检测到 IWayfinderRegistry（索引与指路模块可能未运行），已跳过指路源注入。");
        }

        _context.ZoneContributions.UnregisterByPlugin(Id);

        _contribution = new ZoneContribution
        {
            ZoneId = "module.plugin.quickguide",
            PluginId = Id,
            Title = T("quickguide.title", "系统快捷指路"),
            Description = T("quickguide.description", "常用系统目录与跨模块示例。"),
            IconGlyph = "\uE707",
            Items = BuildCardItems(paths),
            Actions = new List<PluginActionDescriptor>
            {
                new()
                {
                    ActionId = "quickguide.check-reachability",
                    Label = T("quickguide.action.check.label", "刷新路径可达性检查"),
                    Description = T("quickguide.action.check.desc", "重新检测每条系统快捷路径在当前电脑上是否存在并更新状态徽章。"),
                    ExecuteAsync = _ =>
                    {
                        var updated = BuildCardItems(paths);
                        _contribution!.Items.Clear();
                        _contribution.Items.AddRange(updated);
                        var availBadge = T("quickguide.badge.available", "可用");
                        var okCount = updated.Count(i => i.Badge == availBadge);
                        _logger?.Information("QuickGuide 路径可达性检查完成: {Available}/{Total} 可用。", okCount, updated.Count);
                        return Task.FromResult(F("quickguide.action.check.result", "检查完成：{0}/{1} 个系统路径当前可用。", okCount, updated.Count));
                    }
                },
                new()
                {
                    ActionId = "quickguide.add-maintenance-reminder",
                    Label = T("quickguide.action.reminder.label", "添加系统维护提醒（跨模块）"),
                    Description = T("quickguide.action.reminder.desc", "通过 IServiceLocator 与 IModuleManager 动态调用「日常提醒」模块；若模块已停用则安全降级。"),
                    ExecuteAsync = async token =>
                    {
                        if (!_context.Modules.IsModuleRunning("module.reminders") ||
                            !_context.Services.TryGetService<IReminderService>(out var reminders) ||
                            reminders is null)
                        {
                            _logger?.Warning("跨模块调用已安全降级：module.reminders 当前未运行。");
                            return T("quickguide.action.reminder.degraded", "日常提醒模块当前未运行，已安全降级；请先在「模块中心」启用该模块。");
                        }

                        var created = await reminders.AddAsync(
                            title: T("quickguide.action.reminder.title", "检查磁盘与 CompassDesk 日志"),
                            description: T("quickguide.action.reminder.note", "由 QuickGuidePlugin 创建。"),
                            dueAt: DateTimeOffset.Now.AddHours(2),
                            repeatRule: ReminderRepeatRule.None,
                            priority: ReminderPriority.Normal,
                            tags: new[]
                            {
                                T("quickguide.action.reminder.tagPlugin", "插件"),
                                T("quickguide.action.reminder.tagMaintenance", "维护")
                            },
                            ct: token);

                        _logger?.Information("QuickGuidePlugin 已通过跨模块服务创建提醒: {Id} ({Title})", created.Id, created.Title);
                        return F("quickguide.action.reminder.created", "已成功创建提醒「{0}」（到期：{1}）。", created.Title, created.DueAt.ToString("HH:mm"));
                    }
                },
                new()
                {
                    ActionId = "quickguide.emit-test-log",
                    Label = T("quickguide.action.log.label", "写入插件排查测试日志"),
                    Description = T("quickguide.action.log.desc", "通过插件专属 Serilog Logger 写入 Information 与 Debug 日志，便于在「日志排查」模块验证。"),
                    ExecuteAsync = _ =>
                    {
                        _logger?.Information("来自插件 {PluginId} v{Version} 的测试排查日志 (Information)。", Id, Version);
                        _logger?.Debug("来自插件 {PluginId} v{Version} 的详细调试日志 (Debug)，将日志级别调至 Debug 可见。", Id, Version);
                        return Task.FromResult(T("quickguide.action.log.result", "已写入测试日志，请前往「日志排查」模块筛选 Plugin:compassdesk.plugin.quickguide 查看。"));
                    }
                }
            }
        };

        _context.ZoneContributions.RegisterContribution(_contribution);
    }

    private List<SystemRoute> BuildSystemRoutes()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(userProfile, "Downloads");
        var hostsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc");
        var pluginDir = Path.Combine(AppContext.BaseDirectory, "plugins");

        return new List<SystemRoute>
        {
            new(
                "desktop",
                T("quickguide.route.desktop.title", "桌面"),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                T("quickguide.route.desktop.note", "桌面目录"),
                new[] { "desktop", "桌面" }),
            new(
                "downloads",
                T("quickguide.route.downloads.title", "下载"),
                downloads,
                T("quickguide.route.downloads.note", "下载目录"),
                new[] { "downloads", "下载" }),
            new(
                "hosts",
                T("quickguide.route.hosts.title", "Hosts"),
                hostsDir,
                T("quickguide.route.hosts.note", "Windows hosts 目录"),
                new[] { "hosts", "dns", "etc" }),
            new(
                "plugins",
                T("quickguide.route.plugins.title", "插件目录"),
                pluginDir,
                T("quickguide.route.plugins.note", "plugins/ 扩展目录"),
                new[] { "plugin", "plugins", "插件" })
        };
    }

    private List<PluginCardItem> BuildCardItems(List<SystemRoute> routes)
    {
        var avail = T("quickguide.badge.available", "可用");
        var missing = T("quickguide.badge.missing", "缺失");
        return routes.Select(r => new PluginCardItem
        {
            Title = r.Title,
            Detail = $"{r.Note}\n{r.Path}",
            Badge = !string.IsNullOrWhiteSpace(r.Path) && Directory.Exists(r.Path) ? avail : missing,
            TargetPath = r.Path
        }).ToList();
    }

    private sealed record SystemRoute(string Key, string Title, string Path, string Note, string[] Keywords);

    private sealed class SystemPathsWayfinderSource : IWayfinderSource
    {
        private readonly List<SystemRoute> _routes;
        private readonly string _category;

        public string SourceId { get; }
        public string DisplayName { get; }

        public SystemPathsWayfinderSource(string pluginId, string displayName, string category, List<SystemRoute> routes)
        {
            SourceId = $"plugin:{pluginId}";
            DisplayName = displayName;
            _category = category;
            _routes = routes;
        }

        public Task<IReadOnlyList<WayfinderEntry>> GetEntriesAsync(CancellationToken ct = default)
        {
            var entries = _routes
                .Where(r => !string.IsNullOrWhiteSpace(r.Path))
                .Select(r => new WayfinderEntry
                {
                    Id = $"quickguide:{r.Key}",
                    Title = r.Title,
                    Subtitle = r.Path,
                    TargetPath = r.Path,
                    Kind = WayfinderEntryKind.PluginRoute,
                    Category = _category,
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
