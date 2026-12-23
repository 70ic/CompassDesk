using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using Serilog;

namespace CompassDesk.Contracts.Abstractions;

public interface IEventBus
{
    IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : IAppEvent;
    void Publish<TEvent>(TEvent evt) where TEvent : IAppEvent;
}

public interface IServiceLocator
{
    T? GetService<T>() where T : class;
    bool TryGetService<T>(out T? service) where T : class;
    T GetRequiredService<T>() where T : class;
    IReadOnlyList<string> GetRegisteredServiceNames();
}

public interface IServiceRegistry : IServiceLocator
{
    void RegisterSingleton<TService>(TService instance) where TService : class;
    void Unregister<TService>() where TService : class;
}

public interface IModuleContext
{
    IServiceLocator Services { get; }
    IModuleManager Modules { get; }
    IEventBus EventBus { get; }
    IWorkspaceConfigService Config { get; }
    ILogger Logger { get; }
    string DataDirectory { get; }
    string LogDirectory { get; }
}

/// <summary>
/// CompassDesk α0.2 标准模块契约：支持依赖拓扑排序、独立服务注册、生命周期热启停与健康检查。
/// </summary>
public interface IWorkspaceModule
{
    ModuleDescriptor Descriptor { get; }
    void ConfigureServices(IServiceRegistry services, IModuleContext context);
    Task InitializeAsync(IModuleContext context, CancellationToken ct = default);
    Task StartAsync(IModuleContext context, CancellationToken ct = default);
    Task StopAsync(IModuleContext context, CancellationToken ct = default);
    Task ShutdownAsync(IModuleContext context, CancellationToken ct = default);
    Task<ModuleHealthReport> CheckHealthAsync(CancellationToken ct = default);
}

public interface IModuleManager
{
    void RegisterModule(IWorkspaceModule module);
    IReadOnlyList<ModuleRuntimeInfo> GetAllModules();
    IReadOnlyList<ModuleRuntimeInfo> GetRunningModules();
    ModuleRuntimeInfo? GetModule(string moduleId);
    bool IsModuleRunning(string moduleId);
    Task BootAllAsync(CancellationToken ct = default);
    Task BootPendingModulesAsync(CancellationToken ct = default);
    Task UnregisterModuleAsync(string moduleId, CancellationToken ct = default);
    Task<ModuleOperationResult> EnableAndStartModuleAsync(string moduleId, CancellationToken ct = default);
    Task<ModuleOperationResult> StopAndDisableModuleAsync(string moduleId, CancellationToken ct = default);
    Task MoveModuleAsync(string moduleId, int direction, CancellationToken ct = default);
    Task<IReadOnlyList<ModuleHealthReport>> CheckAllHealthAsync(CancellationToken ct = default);
    Task ShutdownAllAsync(CancellationToken ct = default);
}

public interface IWayfinderSource
{
    string SourceId { get; }
    string DisplayName { get; }
    Task<IReadOnlyList<WayfinderEntry>> GetEntriesAsync(CancellationToken ct = default);
    bool CanExecute(WayfinderEntry entry);
    Task<bool> ExecuteAsync(WayfinderEntry entry, CancellationToken ct = default);
}

public interface IWayfinderRegistry
{
    void RegisterSource(IWayfinderSource source);
    void UnregisterSource(string sourceId);
}

public interface IZoneContributionRegistry
{
    void RegisterContribution(ZoneContribution contribution);
    void UnregisterByPlugin(string pluginId);
    IReadOnlyList<ZoneContribution> GetContributions();
}

public interface IPlugin
{
    string Id { get; }
    string Name { get; }
    string Version { get; }
    string Author { get; }
    string Description { get; }
    Task InitializeAsync(IPluginContext context, CancellationToken ct = default);
    Task ShutdownAsync(CancellationToken ct = default);
}

public interface IPluginContext
{
    ILogger Logger { get; }
    IServiceLocator Services { get; }
    IModuleManager Modules { get; }
    IEventBus EventBus { get; }
    IWayfinderRegistry? WayfinderRegistry { get; }
    IDesktopCardRegistry? DesktopCardRegistry { get; }
    IZoneContributionRegistry ZoneContributions { get; }
    IReminderService? Reminders { get; }
    IFocusService? Focus { get; }
    IDesktopCardService? DesktopCards { get; }
    string PluginDataDirectory { get; }
    string HostVersion { get; }
}

public interface IReminderService
{
    bool IsSchedulerRunning { get; }
    IReadOnlyList<ReminderItem> GetAll();
    Task<ReminderItem> AddAsync(
        string title,
        string description,
        DateTimeOffset dueAt,
        ReminderRepeatRule repeatRule = ReminderRepeatRule.None,
        ReminderPriority priority = ReminderPriority.Normal,
        IEnumerable<string>? tags = null,
        CancellationToken ct = default);
    Task<bool> UpdateAsync(ReminderItem item, CancellationToken ct = default);
    Task<bool> DeleteAsync(string id, CancellationToken ct = default);
    Task<bool> ToggleCompleteAsync(string id, CancellationToken ct = default);
    Task<bool> SnoozeAsync(string id, TimeSpan duration, CancellationToken ct = default);
    Task CheckDueRemindersAsync(CancellationToken ct = default);
    void StartScheduler();
    void StopScheduler();
}

public interface IFocusService
{
    bool IsTickerRunning { get; }
    FocusSnapshot CurrentSnapshot { get; }
    bool IsDndActive { get; }
    IReadOnlyList<FocusPreset> GetPresets();
    void SelectPreset(string presetId);
    void StartCustomFocus(
        int focusMinutes,
        int breakMinutes,
        string? taskTitle = null,
        string? linkedReminderId = null,
        bool suppressPopups = true);
    void Start(string? taskTitle = null, string? linkedReminderId = null);
    void Pause();
    void Resume();
    void Reset();
    Task SkipPhaseAsync(CancellationToken ct = default);
    Task AdvanceTickAsync(TimeSpan elapsed, CancellationToken ct = default);
    IReadOnlyList<FocusSessionRecord> GetHistory();
    int GetTodayTotalMinutes();
    int GetTodaySessionCount();
}

public interface IWayfinderService
{
    WayfinderIndexStatus Status { get; }
    IReadOnlyList<WayfinderEntry> Search(string query, WayfinderEntryKind? kindFilter = null, int limit = 80);
    Task<int> RefreshSnapshotFromSourcesAsync(CancellationToken ct = default);
    Task RebuildIndexAsync(CancellationToken ct = default);
    Task<bool> OpenEntryAsync(WayfinderEntry entry, CancellationToken ct = default);
    bool RevealInExplorer(WayfinderEntry entry);
    IReadOnlyList<CustomWaypoint> GetCustomWaypoints();
    Task<CustomWaypoint> AddCustomWaypointAsync(
        string title,
        string targetPath,
        string category,
        string guideNote,
        IEnumerable<string>? keywords = null,
        bool pinnedToOverview = true,
        CancellationToken ct = default);
    Task<bool> DeleteCustomWaypointAsync(string id, CancellationToken ct = default);
    IReadOnlyList<WayfinderIndexRoot> GetIndexRoots();
    Task<WayfinderIndexRoot> AddIndexRootAsync(string displayName, string rootPath, int maxDepth = 2, CancellationToken ct = default);
    Task<bool> RemoveIndexRootAsync(string id, CancellationToken ct = default);
    Task<bool> ToggleIndexRootAsync(string id, bool enabled, CancellationToken ct = default);
    IReadOnlyList<IWayfinderSource> GetRegisteredSources();
}

public interface IWorkspaceConfigService
{
    WorkspaceConfig Current { get; }
    string DataDirectory { get; }
    Task LoadAsync(CancellationToken ct = default);
    Task SaveAsync(CancellationToken ct = default);
    Task UpdateAsync(Action<WorkspaceConfig> mutator, CancellationToken ct = default);
}

public interface IDiagnosticsService
{
    string LogDirectory { get; }
    event Action<LogEntry>? LogReceived;
    ILogger CreateZoneLogger(string zoneName);
    ILogger CreatePluginLogger(string pluginId);
    string GetMinimumLevel();
    void SetMinimumLevel(string levelName);
    IReadOnlyList<LogEntry> GetRecentLogs(
        string? levelFilter = null,
        string? zoneFilter = null,
        string? searchKeyword = null,
        int maxCount = 500);
    void ClearInMemoryLogs();
    Task ExportDiagnosticsReportAsync(string destinationPath, string? extraSummary = null, CancellationToken ct = default);
    void FlushAndClose();
}

public interface IPluginHostService
{
    string PrimaryPluginDirectory { get; }
    IReadOnlyList<PluginRuntimeInfo> Plugins { get; }
    Task LoadBuiltInModulesAsync(CancellationToken ct = default);
    Task LoadUserExtensionsAsync(CancellationToken ct = default);
    Task ReloadAllAsync(CancellationToken ct = default);
    Task SetPluginEnabledAsync(string pluginId, bool enabled, CancellationToken ct = default);
    Task ShutdownAsync(CancellationToken ct = default);
}

public interface ILocalizationService
{
    string TranslateDirectory { get; }
    string CurrentLanguage { get; }
    IReadOnlyList<LanguageOption> AvailableLanguages { get; }
    event Action<string>? LanguageChanged;
    void ReloadAvailableLanguages();
    bool SetLanguage(string languageCode);
    string Get(string key);
    bool TryGet(string key, out string value);
    string Format(string key, params object[] args);
}

public interface IDesktopCardRegistry
{
    void RegisterProvider(DesktopCardProviderRegistration registration);
    void UnregisterProvider(string cardId);
    void UnregisterByOwner(string ownerId);
    void NotifyProviderUpdated(string cardId);
    IReadOnlyList<DesktopCardProviderRegistration> GetProviders();
    DesktopCardProviderRegistration? GetProvider(string cardId);
}

public interface IDesktopCardService
{
    bool HasVisibleCards { get; }
    IReadOnlyList<DesktopCardItem> GetAll();
    DesktopCardItem? GetById(string id);
    IReadOnlyList<DesktopCardProviderRegistration> GetRegisteredProviders();
    DesktopCardProviderRegistration? GetProvider(string cardId);
    void RegisterProvider(DesktopCardProviderRegistration registration);
    void UnregisterProvider(string cardId);
    void NotifyProviderUpdated(string cardId);
    Task<DesktopCardItem> AddNoteCardAsync(string? title = null, string? content = null, CancellationToken ct = default);
    Task<bool> UpdateCardAsync(DesktopCardItem card, CancellationToken ct = default);
    Task<bool> RenameCardAsync(string id, string newTitle, CancellationToken ct = default);
    Task<bool> UpdateContentAsync(string id, string content, CancellationToken ct = default);
    Task<bool> SetVisibilityAsync(string id, bool isVisible, CancellationToken ct = default);
    Task<bool> SetTopmostAsync(string id, bool isTopmost, CancellationToken ct = default);
    Task<bool> SetLockedAsync(string id, bool isLocked, CancellationToken ct = default);
    Task<bool> SetGlassOpacityAsync(string id, double opacity, CancellationToken ct = default);
    Task<bool> UpdateBoundsAsync(string id, double? left, double? top, double width, double height, CancellationToken ct = default);
    Task<bool> SetAllVisibleAsync(bool isVisible, CancellationToken ct = default);
    Task<bool> DeleteCardAsync(string id, CancellationToken ct = default);
}
