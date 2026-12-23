namespace CompassDesk.Contracts.Models;

public enum AppThemeMode
{
    Dark,
    Light
}

/// <summary>
/// 保留用于自动迁移 α0.1 配置中的旧版 ZonePreferences。
/// </summary>
public sealed class ZonePreference
{
    public string ZoneId { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int Order { get; set; }

    public ZonePreference Clone() => new()
    {
        ZoneId = ZoneId,
        Enabled = Enabled,
        Order = Order
    };
}

public sealed class WorkspaceConfig
{
    public AppThemeMode Theme { get; set; } = AppThemeMode.Dark;
    public string AccentHex { get; set; } = "#5B8AF0";
    public string Language { get; set; } = "zh-CN";
    public string DefaultModuleId { get; set; } = "module.overview";
    public int ReminderCheckIntervalSeconds { get; set; } = 5;
    public List<ModulePreference> ModulePreferences { get; set; } = new();

    /// <summary>
    /// 兼容 α0.1 旧配置文件读取，加载后将自动迁移至 ModulePreferences。
    /// </summary>
    public List<ZonePreference>? ZonePreferences { get; set; }

    public List<FocusPreset> FocusPresets { get; set; } = new();
    public string ActiveFocusPresetId { get; set; } = "preset.pomodoro";
    public List<WayfinderIndexRoot> WayfinderRoots { get; set; } = new();
    public string MinimumLogLevel { get; set; } = "Information";
    public List<string> DisabledPluginIds { get; set; } = new();
    public List<string> ExtraPluginDirectories { get; set; } = new();

    public WorkspaceConfig Clone() => new()
    {
        Theme = Theme,
        AccentHex = AccentHex,
        Language = Language,
        DefaultModuleId = DefaultModuleId,
        ReminderCheckIntervalSeconds = ReminderCheckIntervalSeconds,
        ModulePreferences = ModulePreferences.Select(m => m.Clone()).ToList(),
        ZonePreferences = ZonePreferences?.Select(z => z.Clone()).ToList(),
        FocusPresets = FocusPresets.Select(p => p.Clone()).ToList(),
        ActiveFocusPresetId = ActiveFocusPresetId,
        WayfinderRoots = WayfinderRoots.Select(r => r.Clone()).ToList(),
        MinimumLogLevel = MinimumLogLevel,
        DisabledPluginIds = new List<string>(DisabledPluginIds),
        ExtraPluginDirectories = new List<string>(ExtraPluginDirectories)
    };
}
