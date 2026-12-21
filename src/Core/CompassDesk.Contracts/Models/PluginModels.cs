namespace CompassDesk.Contracts.Models;

public enum PluginLoadState
{
    Loaded,
    Disabled,
    Failed
}

/// <summary>
/// plugins/ 目录中的包分层标识，决定 3 阶段启动时的加载顺序。
/// </summary>
public enum PluginTier
{
    /// <summary>
    /// 第 2 阶段：随本体发布、从 plugins/ 动态加载的官方本体模块。
    /// </summary>
    BuiltInModule = 0,

    /// <summary>
    /// 第 3 阶段：用户自行编写的 IWorkspaceModule 模块包。
    /// </summary>
    UserModule = 1,

    /// <summary>
    /// 第 3 阶段：用户自行编写的 IPlugin 扩展插件包。
    /// </summary>
    UserPlugin = 2
}

public sealed class PluginManifest
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = "0.1.0";
    public string Author { get; set; } = "Unknown";
    public string Description { get; set; } = string.Empty;
    public PluginTier Tier { get; set; } = PluginTier.UserPlugin;
    public int LoadPriority { get; set; } = 100;
    public string EntryAssembly { get; set; } = string.Empty;
    public string EntryType { get; set; } = string.Empty;
    public string ModuleType { get; set; } = string.Empty;
    public string MinHostVersion { get; set; } = AppMetadata.DisplayVersion;
}

public sealed class PluginRuntimeInfo
{
    public PluginManifest Manifest { get; init; } = new();
    public PluginTier Tier => Manifest.Tier;
    public string DirectoryPath { get; init; } = string.Empty;
    public PluginLoadState State { get; init; } = PluginLoadState.Loaded;
    public string? ErrorMessage { get; init; }
    public DateTimeOffset? LoadedAt { get; init; }
    public string? RegisteredModuleId { get; set; }
    public int ContributedZoneCount { get; set; }
    public int ContributedSourceCount { get; set; }
}

public sealed class PluginActionDescriptor
{
    public string ActionId { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public Func<CancellationToken, Task<string>> ExecuteAsync { get; init; } = _ => Task.FromResult("已完成");
}

public sealed class PluginCardItem
{
    public string Title { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public string Badge { get; set; } = string.Empty;
    public string? TargetPath { get; set; }
}

public sealed class ZoneContribution
{
    public string ZoneId { get; init; } = string.Empty;
    public string PluginId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string IconGlyph { get; init; } = "🧩";
    public List<PluginCardItem> Items { get; init; } = new();
    public List<PluginActionDescriptor> Actions { get; init; } = new();
    public Func<CancellationToken, Task>? RefreshAsync { get; init; }
}
