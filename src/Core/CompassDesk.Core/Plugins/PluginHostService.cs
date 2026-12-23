using CompassDesk.Contracts;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using CompassDesk.Contracts.Storage;
using Serilog;

namespace CompassDesk.Core.Plugins;

/// <summary>
/// 三阶段动态插件与模块宿主服务：
/// Stage 2: LoadBuiltInModulesAsync() —— 从 plugins/ 加载官方本体模块 (BuiltInModule)
/// Stage 3: LoadUserExtensionsAsync() —— 从 plugins/ 加载用户自定义模块 (UserModule) 与插件 (UserPlugin)
/// </summary>
public sealed class PluginHostService : IPluginHostService
{
    private readonly IWorkspaceConfigService _configService;
    private readonly IDiagnosticsService _diagnostics;
    private readonly IEventBus _eventBus;
    private readonly IServiceLocator _services;
    private readonly IModuleManager _moduleManager;
    private readonly IZoneContributionRegistry _zoneContributions;
    private readonly IDesktopCardRegistry? _desktopCardRegistry;
    private readonly ILogger _logger;

    private readonly object _lock = new();
    private readonly SemaphoreSlim _packageGate = new(1, 1);
    private readonly List<LoadedHandle> _builtInHandles = new();
    private readonly List<LoadedHandle> _userHandles = new();
    private List<PluginRuntimeInfo> _builtInInfos = new();
    private List<PluginRuntimeInfo> _userInfos = new();

    public string PrimaryPluginDirectory { get; }

    public IReadOnlyList<PluginRuntimeInfo> Plugins
    {
        get
        {
            lock (_lock)
            {
                return _builtInInfos.Concat(_userInfos).ToList();
            }
        }
    }

    public PluginHostService(
        string primaryPluginDirectory,
        IWorkspaceConfigService configService,
        IDiagnosticsService diagnostics,
        IEventBus eventBus,
        IServiceLocator services,
        IModuleManager moduleManager,
        IZoneContributionRegistry zoneContributions,
        IDesktopCardRegistry? desktopCardRegistry = null)
    {
        PrimaryPluginDirectory = Path.GetFullPath(primaryPluginDirectory);
        Directory.CreateDirectory(PrimaryPluginDirectory);

        _configService = configService;
        _diagnostics = diagnostics;
        _eventBus = eventBus;
        _services = services;
        _moduleManager = moduleManager;
        _zoneContributions = zoneContributions;
        _desktopCardRegistry = desktopCardRegistry;
        _logger = diagnostics.CreateZoneLogger("Plugins");
    }

    /// <summary>
    /// [Stage 2/3] 从 plugins/ 目录扫描并加载所有官方本体模块 (tier: BuiltInModule)。
    /// </summary>
    public Task LoadBuiltInModulesAsync(CancellationToken ct = default) =>
        RunExclusiveAsync(LoadBuiltInCoreAsync, ct);

    private async Task LoadBuiltInCoreAsync(CancellationToken ct)
    {
        await UnloadHandleListAsync(_builtInHandles, unregisterModules: true, ct).ConfigureAwait(false);

        var discovered = await DiscoverManifestsAsync(ct).ConfigureAwait(false);
        var builtIns = discovered
            .Where(d => d.Manifest is not null && d.Manifest.Tier == PluginTier.BuiltInModule)
            .OrderBy(d => d.Manifest!.LoadPriority)
            .ThenBy(d => d.Manifest!.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var disabledIds = new HashSet<string>(_configService.Current.DisabledPluginIds, StringComparer.OrdinalIgnoreCase);
        var newInfos = new List<PluginRuntimeInfo>();
        var newHandles = new List<LoadedHandle>();

        _logger.Information("[Stage 2/3] 开始从 {Dir} 加载官方本体模块 (发现 {Count} 个) ...", PrimaryPluginDirectory, builtIns.Count);

        var packageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in builtIns)
        {
            var result = await LoadPackageAsync(item, disabledIds, packageIds, ct).ConfigureAwait(false);
            newInfos.Add(result.Info);
            if (result.Handle is not null)
            {
                newHandles.Add(result.Handle);
            }
        }

        lock (_lock)
        {
            _builtInInfos = newInfos;
            _builtInHandles.AddRange(newHandles);
        }

        _logger.Information("[Stage 2/3] 本体模块加载完成: 已加载 {Loaded}/{Total} | 失败 {Failed}",
            newInfos.Count(p => p.State == PluginLoadState.Loaded),
            newInfos.Count,
            newInfos.Count(p => p.State == PluginLoadState.Failed));
    }

    /// <summary>
    /// [Stage 3/3] 从 plugins/ 目录加载或热重载所有用户自定义模块 (UserModule) 与插件 (UserPlugin)。
    /// 不会中断第 2 阶段已加载的官方本体模块。
    /// </summary>
    public Task LoadUserExtensionsAsync(CancellationToken ct = default) =>
        RunExclusiveAsync(LoadUserCoreAsync, ct);

    private async Task LoadUserCoreAsync(CancellationToken ct)
    {
        await UnloadHandleListAsync(_userHandles, unregisterModules: true, ct).ConfigureAwait(false);

        var discovered = await DiscoverManifestsAsync(ct).ConfigureAwait(false);
        var userPackages = discovered
            .Where(d => d.Manifest is null || d.Manifest.Tier != PluginTier.BuiltInModule)
            .OrderBy(d => d.Manifest?.Tier ?? PluginTier.UserPlugin)
            .ThenBy(d => d.Manifest?.LoadPriority ?? 999)
            .ThenBy(d => d.Manifest?.Id ?? d.Directory, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var disabledIds = new HashSet<string>(_configService.Current.DisabledPluginIds, StringComparer.OrdinalIgnoreCase);
        var newInfos = new List<PluginRuntimeInfo>();
        var newHandles = new List<LoadedHandle>();

        _logger.Information("[Stage 3/3] 开始加载用户自定义模块与插件 (发现 {Count} 个) ...", userPackages.Count);

        List<LoadedHandle> builtInSnapshot;
        lock (_lock)
        {
            builtInSnapshot = _builtInHandles.ToList();
        }
        var packageIds = builtInSnapshot.Select(h => h.PluginId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in userPackages)
        {
            var result = await LoadPackageAsync(item, disabledIds, packageIds, ct).ConfigureAwait(false);
            newInfos.Add(result.Info);
            if (result.Handle is not null)
            {
                newHandles.Add(result.Handle);
            }
        }

        lock (_lock)
        {
            _userInfos = newInfos;
            _userHandles.AddRange(newHandles);
        }

        // 启动新注册的用户自定义 IWorkspaceModule
        await _moduleManager.BootPendingModulesAsync(ct).ConfigureAwait(false);

        // 通知指路模块刷新快照
        if (_services.TryGetService<IWayfinderService>(out var wayfinder) && wayfinder is not null)
        {
            await wayfinder.RefreshSnapshotFromSourcesAsync(ct).ConfigureAwait(false);
        }

        _logger.Information(
            "[Stage 3/3] 用户扩展加载完成: 共 {Total} | 已加载 {Loaded} | 已禁用 {Disabled} | 失败 {Failed}",
            newInfos.Count,
            newInfos.Count(p => p.State == PluginLoadState.Loaded),
            newInfos.Count(p => p.State == PluginLoadState.Disabled),
            newInfos.Count(p => p.State == PluginLoadState.Failed));

        _eventBus.Publish(new PluginsReloadedEvent(Plugins));
    }

    public Task ReloadAllAsync(CancellationToken ct = default) => LoadUserExtensionsAsync(ct);

    public Task SetPluginEnabledAsync(string pluginId, bool enabled, CancellationToken ct = default) =>
        RunExclusiveAsync(async token =>
        {
            await _configService.UpdateAsync(cfg =>
            {
                cfg.DisabledPluginIds.RemoveAll(id => string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase));
                if (!enabled)
                {
                    cfg.DisabledPluginIds.Add(pluginId);
                }
            }, token).ConfigureAwait(false);

            _logger.Information("扩展包状态变更: {PluginId} -> {Enabled}，即将重新加载用户扩展。", pluginId, enabled);
            await LoadUserCoreAsync(token).ConfigureAwait(false);
        }, ct);

    public Task ShutdownAsync(CancellationToken ct = default) =>
        RunExclusiveAsync(ShutdownCoreAsync, ct);

    private async Task RunExclusiveAsync(Func<CancellationToken, Task> operation, CancellationToken ct)
    {
        await _packageGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await operation(ct).ConfigureAwait(false);
        }
        finally
        {
            _packageGate.Release();
        }
    }

    private async Task ShutdownCoreAsync(CancellationToken ct)
    {
        await UnloadHandleListAsync(_userHandles, unregisterModules: false, ct).ConfigureAwait(false);
        await UnloadHandleListAsync(_builtInHandles, unregisterModules: false, ct).ConfigureAwait(false);
        lock (_lock)
        {
            _userInfos.Clear();
            _builtInInfos.Clear();
        }
    }

    private async Task UnloadHandleListAsync(List<LoadedHandle> targetList, bool unregisterModules, CancellationToken ct)
    {
        List<LoadedHandle> toUnload;
        lock (_lock)
        {
            toUnload = targetList.ToList();
            targetList.Clear();
        }

        var wayfinderRegistry = _services.GetService<IWayfinderRegistry>();
        var desktopCardRegistry = _desktopCardRegistry ?? _services.GetService<IDesktopCardRegistry>();

        foreach (var handle in toUnload.AsEnumerable().Reverse())
        {
            if (handle.PluginInstance is not null)
            {
                try
                {
                    await handle.PluginInstance.ShutdownAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "卸载插件 {PluginId} 时 ShutdownAsync 抛出异常", handle.PluginId);
                }
            }

            if (wayfinderRegistry is not null)
            {
                foreach (var sourceId in handle.RegisteredSourceIds)
                {
                    wayfinderRegistry.UnregisterSource(sourceId);
                }
            }

            if (desktopCardRegistry is not null)
            {
                foreach (var cardId in handle.RegisteredDesktopCardIds)
                {
                    desktopCardRegistry.UnregisterProvider(cardId);
                }
                desktopCardRegistry.UnregisterByOwner(handle.PluginId);
            }

            _zoneContributions.UnregisterByPlugin(handle.PluginId);

            if (unregisterModules && !string.IsNullOrWhiteSpace(handle.RegisteredModuleId))
            {
                await _moduleManager.UnregisterModuleAsync(handle.RegisteredModuleId, ct).ConfigureAwait(false);
            }

            handle.LoadContext.Unload();
        }
    }

    private async Task<List<DiscoveredManifest>> DiscoverManifestsAsync(CancellationToken ct)
    {
        var config = _configService.Current;
        var scanRoots = new List<string> { PrimaryPluginDirectory };
        foreach (var extra in config.ExtraPluginDirectories)
        {
            if (!string.IsNullOrWhiteSpace(extra) && Directory.Exists(extra))
            {
                scanRoots.Add(Path.GetFullPath(extra));
            }
        }

        var results = new List<DiscoveredManifest>();
        foreach (var root in scanRoots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(root))
            {
                continue;
            }

            string[] directories;
            try
            {
                directories = Directory.GetDirectories(root);
                Array.Sort(directories, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.Warning(ex, "无法读取插件目录 {Directory}", root);
                continue;
            }

            foreach (var dir in directories)
            {
                var manifestPath = Path.Combine(dir, "plugin.json");
                if (!File.Exists(manifestPath))
                {
                    continue;
                }

                try
                {
                    var manifest = await JsonFileStore.LoadAsync<PluginManifest>(manifestPath, ct).ConfigureAwait(false);
                    if (manifest is null || string.IsNullOrWhiteSpace(manifest.Id) || string.IsNullOrWhiteSpace(manifest.EntryAssembly))
                    {
                        throw new InvalidDataException("plugin.json 缺少必需字段 id 或 entryAssembly。");
                    }

                    ValidateManifest(manifest, dir, root);
                    manifest.Name = string.IsNullOrWhiteSpace(manifest.Name) ? manifest.Id : manifest.Name;
                    manifest.Version ??= "0.0.0";
                    manifest.Description ??= string.Empty;
                    results.Add(new DiscoveredManifest(dir, manifestPath, manifest, null));
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "解析插件清单失败: {ManifestPath}", manifestPath);
                    results.Add(new DiscoveredManifest(dir, manifestPath, null, ex.Message));
                }
            }
        }

        return results;
    }

    private async Task<(PluginRuntimeInfo Info, LoadedHandle? Handle)> LoadPackageAsync(
        DiscoveredManifest discovered,
        HashSet<string> disabledIds,
        HashSet<string> packageIds,
        CancellationToken ct)
    {
        if (discovered.Manifest is null)
        {
            return (new PluginRuntimeInfo
            {
                Manifest = new PluginManifest
                {
                    Id = $"invalid.{Path.GetFileName(discovered.Directory)}",
                    Name = Path.GetFileName(discovered.Directory),
                    Description = "清单文件解析失败",
                    Tier = PluginTier.UserPlugin
                },
                DirectoryPath = discovered.Directory,
                State = PluginLoadState.Failed,
                ErrorMessage = $"清单解析失败: {discovered.ParseError}"
            }, null);
        }

        var manifest = discovered.Manifest;

        // 仅允许对用户扩展包启用禁用名单，本体模块由「模块中心」热启停控制
        if (manifest.Tier != PluginTier.BuiltInModule && disabledIds.Contains(manifest.Id))
        {
            _logger.Information("跳过已禁用的用户扩展: {PluginId} ({Name})", manifest.Id, manifest.Name);
            return (new PluginRuntimeInfo
            {
                Manifest = manifest,
                DirectoryPath = discovered.Directory,
                State = PluginLoadState.Disabled
            }, null);
        }

        if (!packageIds.Add(manifest.Id))
        {
            return (new PluginRuntimeInfo
            {
                Manifest = manifest,
                DirectoryPath = discovered.Directory,
                State = PluginLoadState.Failed,
                ErrorMessage = $"重复的扩展包 ID: {manifest.Id}"
            }, null);
        }

        var assemblyPath = Path.Combine(discovered.Directory, manifest.EntryAssembly);
        if (!File.Exists(assemblyPath))
        {
            var err = $"找不到入口程序集: {manifest.EntryAssembly}";
            _logger.Error("加载 {Tier} {PluginId} 失败: {Error}", manifest.Tier, manifest.Id, err);
            return (new PluginRuntimeInfo
            {
                Manifest = manifest,
                DirectoryPath = discovered.Directory,
                State = PluginLoadState.Failed,
                ErrorMessage = err
            }, null);
        }

        PluginLoadContext? loadContext = null;
        var registeredSourceIds = new List<string>();
        var registeredDesktopCardIds = new List<string>();
        string? registeredModuleId = null;
        IPlugin? pluginInstance = null;
        var zoneContributionCount = 0;

        try
        {
            loadContext = new PluginLoadContext(assemblyPath);
            var assembly = loadContext.LoadFromAssemblyPath(assemblyPath);

            // 1. 尝试发现并注册 IWorkspaceModule
            Type? moduleType = null;
            if (!string.IsNullOrWhiteSpace(manifest.ModuleType))
            {
                moduleType = assembly.GetType(manifest.ModuleType, throwOnError: false);
            }
            else if (manifest.Tier is PluginTier.BuiltInModule or PluginTier.UserModule)
            {
                moduleType = assembly.GetTypes()
                    .FirstOrDefault(t => typeof(IWorkspaceModule).IsAssignableFrom(t) && !t.IsAbstract && t.IsClass);
            }

            if (moduleType is not null && typeof(IWorkspaceModule).IsAssignableFrom(moduleType))
            {
                if (Activator.CreateInstance(moduleType) is not IWorkspaceModule wsModule)
                {
                    throw new InvalidOperationException($"无法实例化模块类型 {moduleType.FullName}。");
                }
                if (wsModule.Descriptor.IsCoreModule || _moduleManager.GetModule(wsModule.Descriptor.ModuleId) is not null)
                {
                    throw new InvalidOperationException($"模块 ID 已注册或属于宿主核心: {wsModule.Descriptor.ModuleId}");
                }
                _moduleManager.RegisterModule(wsModule);
                registeredModuleId = wsModule.Descriptor.ModuleId;
            }

            // 2. 尝试发现并初始化 IPlugin
            Type? entryType = null;
            if (!string.IsNullOrWhiteSpace(manifest.EntryType))
            {
                entryType = assembly.GetType(manifest.EntryType, throwOnError: false);
            }
            else if (manifest.Tier == PluginTier.UserPlugin || registeredModuleId is null)
            {
                entryType = assembly.GetTypes()
                    .FirstOrDefault(t => typeof(IPlugin).IsAssignableFrom(t) && !t.IsAbstract && t.IsClass);
            }

            if (entryType is not null && typeof(IPlugin).IsAssignableFrom(entryType))
            {
                if (Activator.CreateInstance(entryType) is not IPlugin plugin)
                {
                    throw new InvalidOperationException($"无法实例化插件类型 {entryType.FullName}。");
                }

                var wayfinderRegistry = _services.GetService<IWayfinderRegistry>();
                IWayfinderRegistry? trackingWayfinder = wayfinderRegistry is not null
                    ? new TrackingWayfinderRegistry(wayfinderRegistry, registeredSourceIds)
                    : null;
                var desktopCardRegistry = _desktopCardRegistry ?? _services.GetService<IDesktopCardRegistry>();
                IDesktopCardRegistry? trackingDesktopCards = desktopCardRegistry is not null
                    ? new TrackingDesktopCardRegistry(desktopCardRegistry, manifest.Id, registeredDesktopCardIds)
                    : null;
                var trackingContributions = new TrackingZoneContributionRegistry(_zoneContributions, manifest.Id);

                var pluginDataDir = Path.Combine(_configService.DataDirectory, "plugins", manifest.Id);
                Directory.CreateDirectory(pluginDataDir);

                var context = new PluginContext(
                    logger: _diagnostics.CreatePluginLogger(manifest.Id),
                    services: _services,
                    modules: _moduleManager,
                    eventBus: _eventBus,
                    wayfinderRegistry: trackingWayfinder,
                    desktopCardRegistry: trackingDesktopCards,
                    zoneContributions: trackingContributions,
                    pluginDataDirectory: pluginDataDir,
                    hostVersion: AppMetadata.DisplayVersion);

                pluginInstance = plugin;
                await plugin.InitializeAsync(context, ct).ConfigureAwait(false);
                zoneContributionCount = trackingContributions.Count;
            }

            if (registeredModuleId is null && pluginInstance is null)
            {
                throw new TypeLoadException($"程序集 {manifest.EntryAssembly} 中未找到实现 IWorkspaceModule 或 IPlugin 的入口类型。");
            }

            _logger.Information(
                "已从 plugins/ 加载 [{Tier}] {PluginId} ({Name} v{Version}) | 模块={ModuleId} 索引源={Sources} 扩展卡片={Zones}",
                manifest.Tier, manifest.Id, manifest.Name, manifest.Version,
                registeredModuleId ?? "(无)", registeredSourceIds.Count, zoneContributionCount);

            var info = new PluginRuntimeInfo
            {
                Manifest = manifest,
                DirectoryPath = discovered.Directory,
                State = PluginLoadState.Loaded,
                LoadedAt = DateTimeOffset.Now,
                RegisteredModuleId = registeredModuleId,
                ContributedSourceCount = registeredSourceIds.Count,
                ContributedZoneCount = zoneContributionCount
            };

            return (info, new LoadedHandle(manifest.Id, pluginInstance, registeredModuleId, loadContext, registeredSourceIds, registeredDesktopCardIds));
        }
        catch (Exception ex)
        {
            if (pluginInstance is not null)
            {
                try { await pluginInstance.ShutdownAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception cleanupError)
                {
                    _logger.Warning(cleanupError, "清理初始化失败的插件 {PluginId} 时发生异常", manifest.Id);
                }
            }
            var wayfinderRegistry = _services.GetService<IWayfinderRegistry>();
            if (wayfinderRegistry is not null)
            {
                foreach (var sid in registeredSourceIds)
                {
                    wayfinderRegistry.UnregisterSource(sid);
                }
            }
            var desktopCardRegistry = _desktopCardRegistry ?? _services.GetService<IDesktopCardRegistry>();
            if (desktopCardRegistry is not null)
            {
                foreach (var cid in registeredDesktopCardIds)
                {
                    desktopCardRegistry.UnregisterProvider(cid);
                }
                desktopCardRegistry.UnregisterByOwner(manifest.Id);
            }
            _zoneContributions.UnregisterByPlugin(manifest.Id);
            if (!string.IsNullOrWhiteSpace(registeredModuleId))
            {
                await _moduleManager.UnregisterModuleAsync(registeredModuleId, ct).ConfigureAwait(false);
            }
            loadContext?.Unload();

            _logger.Error(ex, "加载或初始化 [{Tier}] {PluginId} ({Name}) 失败", manifest.Tier, manifest.Id, manifest.Name);
            return (new PluginRuntimeInfo
            {
                Manifest = manifest,
                DirectoryPath = discovered.Directory,
                State = PluginLoadState.Failed,
                ErrorMessage = ex.Message
            }, null);
        }
    }

    private void ValidateManifest(PluginManifest manifest, string directory, string root)
    {
        static bool IsFileName(string value) =>
            value == value.Trim() && !value.EndsWith('.') &&
            value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
            value.IndexOfAny(['/', '\\', ':']) < 0;

        if (!IsFileName(manifest.Id) || !Enum.IsDefined(manifest.Tier))
            throw new InvalidDataException("无效的插件 ID 或类型。");

        if (manifest.Tier == PluginTier.BuiltInModule &&
            !string.Equals(root, PrimaryPluginDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("本体模块必须位于主插件目录。");

        if (!IsFileName(manifest.EntryAssembly) ||
            !string.Equals(Path.GetExtension(manifest.EntryAssembly), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("入口程序集必须为包内的 DLL 文件名。");

        var entry = new FileInfo(Path.Combine(directory, manifest.EntryAssembly));
        if (entry.Exists && (entry.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("入口程序集不能是链接。");
    }

    private sealed record DiscoveredManifest(
        string Directory,
        string ManifestPath,
        PluginManifest? Manifest,
        string? ParseError);

    private sealed record LoadedHandle(
        string PluginId,
        IPlugin? PluginInstance,
        string? RegisteredModuleId,
        PluginLoadContext LoadContext,
        List<string> RegisteredSourceIds,
        List<string> RegisteredDesktopCardIds);

    private sealed class PluginContext : IPluginContext
    {
        public ILogger Logger { get; }
        public IServiceLocator Services { get; }
        public IModuleManager Modules { get; }
        public IEventBus EventBus { get; }
        public IWayfinderRegistry? WayfinderRegistry { get; }
        public IDesktopCardRegistry? DesktopCardRegistry { get; }
        public IZoneContributionRegistry ZoneContributions { get; }
        public IReminderService? Reminders => Services.GetService<IReminderService>();
        public IFocusService? Focus => Services.GetService<IFocusService>();
        public IDesktopCardService? DesktopCards => Services.GetService<IDesktopCardService>();
        public string PluginDataDirectory { get; }
        public string HostVersion { get; }

        public PluginContext(
            ILogger logger,
            IServiceLocator services,
            IModuleManager modules,
            IEventBus eventBus,
            IWayfinderRegistry? wayfinderRegistry,
            IDesktopCardRegistry? desktopCardRegistry,
            IZoneContributionRegistry zoneContributions,
            string pluginDataDirectory,
            string hostVersion)
        {
            Logger = logger;
            Services = services;
            Modules = modules;
            EventBus = eventBus;
            WayfinderRegistry = wayfinderRegistry;
            DesktopCardRegistry = desktopCardRegistry;
            ZoneContributions = zoneContributions;
            PluginDataDirectory = pluginDataDirectory;
            HostVersion = hostVersion;
        }
    }

    private sealed class TrackingDesktopCardRegistry : IDesktopCardRegistry
    {
        private readonly IDesktopCardRegistry _inner;
        private readonly string _ownerId;
        private readonly List<string> _trackedIds;

        public TrackingDesktopCardRegistry(IDesktopCardRegistry inner, string ownerId, List<string> trackedIds)
        {
            _inner = inner;
            _ownerId = ownerId;
            _trackedIds = trackedIds;
        }

        public void RegisterProvider(DesktopCardProviderRegistration registration)
        {
            ArgumentNullException.ThrowIfNull(registration);
            if (!string.Equals(registration.OwnerId, _ownerId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"桌面卡片 OwnerId 必须与插件 ID 一致: {_ownerId}");
            }
            var existing = _inner.GetProvider(registration.CardId);
            if (existing is not null && !string.Equals(existing.OwnerId, _ownerId, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"桌面卡片 ID 已被其他模块或插件注册: {registration.CardId}");
            }
            _inner.RegisterProvider(registration);
            if (!_trackedIds.Contains(registration.CardId, StringComparer.OrdinalIgnoreCase))
            {
                _trackedIds.Add(registration.CardId);
            }
        }

        public void UnregisterProvider(string cardId)
        {
            if (!_trackedIds.Contains(cardId, StringComparer.OrdinalIgnoreCase)) return;
            _inner.UnregisterProvider(cardId);
            _trackedIds.RemoveAll(id => string.Equals(id, cardId, StringComparison.OrdinalIgnoreCase));
        }

        public void UnregisterByOwner(string ownerId)
        {
            if (!string.Equals(ownerId, _ownerId, StringComparison.OrdinalIgnoreCase)) return;
            _inner.UnregisterByOwner(_ownerId);
            _trackedIds.Clear();
        }

        public void NotifyProviderUpdated(string cardId)
        {
            if (!_trackedIds.Contains(cardId, StringComparer.OrdinalIgnoreCase)) return;
            _inner.NotifyProviderUpdated(cardId);
        }

        public IReadOnlyList<DesktopCardProviderRegistration> GetProviders() => _inner.GetProviders();

        public DesktopCardProviderRegistration? GetProvider(string cardId) => _inner.GetProvider(cardId);
    }

    private sealed class TrackingWayfinderRegistry : IWayfinderRegistry
    {
        private readonly IWayfinderRegistry _inner;
        private readonly List<string> _trackedIds;

        public TrackingWayfinderRegistry(IWayfinderRegistry inner, List<string> trackedIds)
        {
            _inner = inner;
            _trackedIds = trackedIds;
        }

        public void RegisterSource(IWayfinderSource source)
        {
            if (!_trackedIds.Contains(source.SourceId, StringComparer.OrdinalIgnoreCase) &&
                _inner is IWayfinderService service &&
                service.GetRegisteredSources().Any(s => string.Equals(s.SourceId, source.SourceId, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"指路源 ID 已注册: {source.SourceId}");
            _inner.RegisterSource(source);
            if (!_trackedIds.Contains(source.SourceId, StringComparer.OrdinalIgnoreCase))
            {
                _trackedIds.Add(source.SourceId);
            }
        }

        public void UnregisterSource(string sourceId)
        {
            if (!_trackedIds.Contains(sourceId, StringComparer.OrdinalIgnoreCase)) return;
            _inner.UnregisterSource(sourceId);
            _trackedIds.RemoveAll(id => string.Equals(id, sourceId, StringComparison.OrdinalIgnoreCase));
        }
    }

    private sealed class TrackingZoneContributionRegistry : IZoneContributionRegistry
    {
        private readonly IZoneContributionRegistry _inner;
        public int Count { get; private set; }

        private readonly string _pluginId;

        public TrackingZoneContributionRegistry(IZoneContributionRegistry inner, string pluginId)
        {
            _inner = inner;
            _pluginId = pluginId;
        }

        public void RegisterContribution(ZoneContribution contribution)
        {
            if (contribution.PluginId != _pluginId)
                throw new InvalidOperationException("扩展卡片与插件 ID 不匹配。");
            _inner.RegisterContribution(contribution);
            Count++;
        }

        public void UnregisterByPlugin(string pluginId)
        {
            if (pluginId == _pluginId) _inner.UnregisterByPlugin(pluginId);
        }

        public IReadOnlyList<ZoneContribution> GetContributions() => _inner.GetContributions();
    }
}
