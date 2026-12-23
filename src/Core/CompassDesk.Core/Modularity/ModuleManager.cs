using System.Diagnostics;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using Serilog;

namespace CompassDesk.Core.Modularity;

/// <summary>
/// CompassDesk α0.2 模块化内核管理器：
/// 负责模块依赖拓扑排序(Kahn)、分阶段增量启动(BootPendingModulesAsync)、环路/缺失依赖检测、
/// 运行期热启停、动态卸载(UnregisterModuleAsync)与健康检查。
/// </summary>
public sealed class ModuleManager : IModuleManager
{
    private readonly IServiceRegistry _services;
    private readonly IWorkspaceConfigService _configService;
    private readonly IEventBus _eventBus;
    private readonly IDiagnosticsService _diagnostics;
    private readonly ILocalizationService? _localization;
    private readonly ILogger _logger;
    private readonly string _dataDirectory;
    private readonly string _logDirectory;

    private readonly object _lock = new();
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly Dictionary<string, ModuleSlot> _slots = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _bootOrder = new();
    private Dictionary<string, ModulePreference> _prefsCache = new(StringComparer.OrdinalIgnoreCase);
    private IDisposable? _configSub;

    public ModuleManager(
        string dataDirectory,
        string logDirectory,
        IServiceRegistry services,
        IWorkspaceConfigService configService,
        IEventBus eventBus,
        IDiagnosticsService diagnostics,
        ILocalizationService? localization = null)
    {
        _dataDirectory = Path.GetFullPath(dataDirectory);
        _logDirectory = Path.GetFullPath(logDirectory);
        _services = services;
        _configService = configService;
        _eventBus = eventBus;
        _diagnostics = diagnostics;
        _localization = localization;
        _logger = diagnostics.CreateZoneLogger("Kernel");
        RefreshPrefsCache(_configService.Current);
        _configSub = _eventBus.Subscribe<ConfigChangedEvent>(evt => RefreshPrefsCache(evt.Config));
    }

    private void RefreshPrefsCache(WorkspaceConfig config)
    {
        var map = new Dictionary<string, ModulePreference>(config.ModulePreferences.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var p in config.ModulePreferences)
        {
            if (p is not null && !string.IsNullOrWhiteSpace(p.ModuleId))
            {
                map[p.ModuleId] = p.Clone();
            }
        }
        lock (_lock)
        {
            _prefsCache = map;
        }
    }

    private string LocText(string key, string fallback) =>
        _localization is not null && _localization.TryGet(key, out var val) ? val : fallback;

    private string LocFormat(string key, string fallback, params object[] args)
    {
        var template = _localization is not null && _localization.TryGet(key, out var val) ? val : fallback;
        return string.Format(template, args);
    }

    private string LocModuleName(ModuleDescriptor d) =>
        _localization is not null && _localization.TryGet($"module.{d.ModuleId}.name", out var val) ? val : d.DisplayName;

    public void RegisterModule(IWorkspaceModule module)
    {
        ArgumentNullException.ThrowIfNull(module);
        var id = module.Descriptor.ModuleId;
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new ArgumentException("ModuleId 不能为空。", nameof(module));
        }

        lock (_lock)
        {
            if (_slots.ContainsKey(id))
            {
                _logger.Warning("模块 {ModuleId} 已存在，忽略重复注册。", id);
                return;
            }

            _slots[id] = new ModuleSlot(module)
            {
                State = ModuleLifecycleState.Registered,
                Order = module.Descriptor.DefaultOrder,
                Enabled = true
            };
        }

        _logger.Debug("已注册模块: {ModuleId} ({DisplayName} v{Version})",
            id, module.Descriptor.DisplayName, module.Descriptor.Version);
    }

    public IReadOnlyList<ModuleRuntimeInfo> GetAllModules()
    {
        lock (_lock)
        {
            var prefs = _prefsCache;
            return _slots.Values
                .Select(slot =>
                {
                    var order = prefs.TryGetValue(slot.ModuleId, out var pref)
                        ? pref.Order
                        : slot.Module.Descriptor.DefaultOrder;
                    var enabled = slot.Module.Descriptor.IsCoreModule ||
                                  (prefs.TryGetValue(slot.ModuleId, out pref) ? pref.Enabled : slot.Enabled);

                    return new ModuleRuntimeInfo
                    {
                        Descriptor = slot.Module.Descriptor,
                        State = slot.State,
                        Enabled = enabled,
                        Order = order,
                        StartupDurationMs = slot.StartupDurationMs,
                        LastError = slot.LastError,
                        LastHealth = slot.LastHealth
                    };
                })
                .OrderBy(m => m.Order)
                .ThenBy(m => m.Descriptor.DefaultOrder)
                .ToList();
        }
    }

    public IReadOnlyList<ModuleRuntimeInfo> GetRunningModules() =>
        GetAllModules().Where(m => m.State == ModuleLifecycleState.Running).ToList();

    public ModuleRuntimeInfo? GetModule(string moduleId) =>
        GetAllModules().FirstOrDefault(m => string.Equals(m.Descriptor.ModuleId, moduleId, StringComparison.OrdinalIgnoreCase));

    public bool IsModuleRunning(string moduleId)
    {
        lock (_lock)
        {
            return _slots.TryGetValue(moduleId, out var slot) && slot.State == ModuleLifecycleState.Running;
        }
    }

    public Task BootAllAsync(CancellationToken ct = default) => BootPendingModulesAsync(ct);

    public async Task BootPendingModulesAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await BootPendingModulesCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task BootPendingModulesCoreAsync(CancellationToken ct)
    {
        RefreshPrefsCache(_configService.Current);

        List<ModuleSlot> pendingSlots;
        HashSet<string> alreadyKnownIds;
        lock (_lock)
        {
            var prefs = _prefsCache;
            foreach (var slot in _slots.Values)
            {
                if (prefs.TryGetValue(slot.ModuleId, out var pref))
                {
                    slot.Order = pref.Order;
                    slot.Enabled = slot.Module.Descriptor.IsCoreModule || pref.Enabled;
                }
                else
                {
                    slot.Order = slot.Module.Descriptor.DefaultOrder;
                    slot.Enabled = true;
                }
            }

            pendingSlots = _slots.Values
                .Where(s => s.State == ModuleLifecycleState.Registered)
                .ToList();
            alreadyKnownIds = _slots.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        if (pendingSlots.Count == 0)
        {
            return;
        }

        var missingErrors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var sortedIds = TopologicalSort(pendingSlots, alreadyKnownIds, missingErrors, out var cyclicIds);

        foreach (var (id, error) in missingErrors)
        {
            SetSlotFaulted(id, error);
            _logger.Error("模块 {ModuleId} 依赖校验失败: {Error}", id, error);
        }

        foreach (var id in cyclicIds)
        {
            var err = "检测到模块循环强依赖，已拒绝启动该环路中的模块。";
            SetSlotFaulted(id, err);
            _logger.Error("模块 {ModuleId} 依赖校验失败: {Error}", id, err);
        }

        lock (_lock)
        {
            foreach (var id in sortedIds)
            {
                if (!_bootOrder.Contains(id, StringComparer.OrdinalIgnoreCase))
                {
                    _bootOrder.Add(id);
                }
            }
        }

        _logger.Information("本次拓扑启动批次 ({Count} 个模块): {Order}", sortedIds.Count, string.Join(" -> ", sortedIds));

        foreach (var id in sortedIds)
        {
            var slot = GetSlot(id);
            if (slot is null)
            {
                continue;
            }

            ModuleLifecycleState slotState;
            bool slotEnabled;
            lock (_lock)
            {
                slotState = slot.State;
                slotEnabled = slot.Enabled;
            }

            if (slotState == ModuleLifecycleState.Faulted)
            {
                continue;
            }

            if (!slotEnabled && !slot.Module.Descriptor.IsCoreModule)
            {
                TransitionState(slot, ModuleLifecycleState.Disabled, "配置中已禁用");
                _logger.Information("模块 {ModuleId} ({Name}) 已禁用，跳过启动。", id, slot.Module.Descriptor.DisplayName);
                continue;
            }

            var failedDep = slot.Module.Descriptor.Dependencies
                .FirstOrDefault(dep => !IsModuleRunning(dep));
            if (failedDep is not null)
            {
                var err = $"依赖模块 {failedDep} 未处于运行状态，无法启动。";
                SetSlotFaulted(id, err);
                _logger.Error("模块 {ModuleId} 启动被阻止: {Error}", id, err);
                continue;
            }

            await BootSingleSlotAsync(slot, ct).ConfigureAwait(false);
        }

        var summary = GetAllModules();
        _logger.Information(
            "模块内核当前状态: 总计 {Total} | 运行中 {Running} | 已禁用 {Disabled} | 异常 {Faulted}",
            summary.Count,
            summary.Count(m => m.State == ModuleLifecycleState.Running),
            summary.Count(m => m.State == ModuleLifecycleState.Disabled),
            summary.Count(m => m.State == ModuleLifecycleState.Faulted));
    }

    public async Task UnregisterModuleAsync(string moduleId, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ModuleSlot? slot;
            ModuleLifecycleState state;
            bool isInitialized;
            lock (_lock)
            {
                if (!_slots.TryGetValue(moduleId, out slot))
                {
                    return;
                }
                state = slot.State;
                isInitialized = slot.IsInitialized;
            }

            var ctx = CreateContext(slot.ModuleId);
            if (state == ModuleLifecycleState.Running)
            {
                try
                {
                    await slot.Module.StopAsync(ctx, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "卸载模块 {ModuleId} 时 StopAsync 异常", moduleId);
                }
            }

            if (isInitialized)
            {
                try
                {
                    await slot.Module.ShutdownAsync(ctx, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger.Error(ex, "卸载模块 {ModuleId} 时 ShutdownAsync 异常", moduleId);
                }
            }

            ModuleLifecycleState prev;
            lock (_lock)
            {
                prev = slot.State;
                _slots.Remove(moduleId);
                _bootOrder.RemoveAll(id => string.Equals(id, moduleId, StringComparison.OrdinalIgnoreCase));
            }

            _eventBus.Publish(new ModuleStateChangedEvent(moduleId, prev, ModuleLifecycleState.Stopped, "模块已卸载"));
            _logger.Information("已动态注销模块: {ModuleId}", moduleId);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<ModuleOperationResult> EnableAndStartModuleAsync(string moduleId, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var slot = GetSlot(moduleId);
            if (slot is null)
            {
                return new ModuleOperationResult(false, LocFormat("moduleOp.notFound", "未找到模块: {0}", moduleId), ModuleLifecycleState.Stopped);
            }

            ModuleLifecycleState state;
            int order;
            lock (_lock)
            {
                state = slot.State;
                order = slot.Order;
            }

            if (state == ModuleLifecycleState.Running)
            {
                return new ModuleOperationResult(true, LocFormat("moduleOp.alreadyRunning", "模块「{0}」已在运行中。", LocModuleName(slot.Module.Descriptor)), state);
            }

            var unreadyDep = slot.Module.Descriptor.Dependencies
                .FirstOrDefault(dep => !IsModuleRunning(dep));
            if (unreadyDep is not null)
            {
                var depSlot = GetSlot(unreadyDep);
                var depName = depSlot is not null ? LocModuleName(depSlot.Module.Descriptor) : unreadyDep;
                var msg = LocFormat("moduleOp.depNotRunning", "无法启动「{0}」：依赖模块「{1}」({2}) 尚未运行。", LocModuleName(slot.Module.Descriptor), depName, unreadyDep);
                _logger.Warning(msg);
                return new ModuleOperationResult(false, msg, state);
            }

            await PersistModuleEnabledAsync(moduleId, enabled: true, order, ct).ConfigureAwait(false);
            lock (_lock)
            {
                slot.Enabled = true;
            }

            var ok = await BootSingleSlotAsync(slot, ct).ConfigureAwait(false);
            string? lastError;
            lock (_lock)
            {
                state = slot.State;
                lastError = slot.LastError;
            }
            if (!ok)
            {
                return new ModuleOperationResult(false, LocFormat("moduleOp.startFailed", "启动失败：{0}", lastError ?? string.Empty), state);
            }

            return new ModuleOperationResult(true, LocFormat("moduleOp.started", "已启动模块「{0}」。", LocModuleName(slot.Module.Descriptor)), state);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<ModuleOperationResult> StopAndDisableModuleAsync(string moduleId, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var slot = GetSlot(moduleId);
            if (slot is null)
            {
                return new ModuleOperationResult(false, LocFormat("moduleOp.notFound", "未找到模块: {0}", moduleId), ModuleLifecycleState.Stopped);
            }

            ModuleLifecycleState state;
            int order;
            lock (_lock)
            {
                state = slot.State;
                order = slot.Order;
            }

            if (slot.Module.Descriptor.IsCoreModule)
            {
                var msg = LocFormat("moduleOp.coreCannotDisable", "核心模块「{0}」不允许停用。", LocModuleName(slot.Module.Descriptor));
                _logger.Warning(msg);
                return new ModuleOperationResult(false, msg, state);
            }

            List<ModuleSlot> dependents;
            lock (_lock)
            {
                dependents = _slots.Values
                    .Where(s => s.State == ModuleLifecycleState.Running &&
                                s.Module.Descriptor.Dependencies.Contains(moduleId, StringComparer.OrdinalIgnoreCase))
                    .ToList();
            }

            if (dependents.Count > 0)
            {
                var names = string.Join(", ", dependents.Select(d => $"{LocModuleName(d.Module.Descriptor)}({d.ModuleId})"));
                var msg = LocFormat("moduleOp.hasDependents", "无法停用「{0}」：以下运行中模块强依赖它：{1}。", LocModuleName(slot.Module.Descriptor), names);
                _logger.Warning(msg);
                return new ModuleOperationResult(false, msg, state);
            }

            if (state == ModuleLifecycleState.Running)
            {
                try
                {
                    var ctx = CreateContext(slot.ModuleId);
                    await slot.Module.StopAsync(ctx, ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    lock (_lock)
                    {
                        slot.LastError = ex.Message;
                    }
                    TransitionState(slot, ModuleLifecycleState.Faulted, ex.Message);
                    _logger.Error(ex, "停止模块 {ModuleId} 时发生异常", moduleId);
                    return new ModuleOperationResult(false, LocFormat("moduleOp.stopException", "停止模块时异常：{0}", ex.Message), ModuleLifecycleState.Faulted);
                }
            }

            lock (_lock)
            {
                slot.Enabled = false;
                slot.LastError = null;
            }
            await PersistModuleEnabledAsync(moduleId, enabled: false, order, ct).ConfigureAwait(false);
            TransitionState(slot, ModuleLifecycleState.Disabled, "用户手动停用");
            _logger.Information("已热停用模块: {ModuleId} ({Name})", moduleId, slot.Module.Descriptor.DisplayName);

            return new ModuleOperationResult(true, LocFormat("moduleOp.stopped", "已停用模块「{0}」。", LocModuleName(slot.Module.Descriptor)), ModuleLifecycleState.Disabled);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task MoveModuleAsync(string moduleId, int direction, CancellationToken ct = default)
    {
        if (direction == 0)
        {
            return;
        }

        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ordered = GetAllModules().ToList();
            var index = ordered.FindIndex(m => string.Equals(m.Descriptor.ModuleId, moduleId, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return;
            }

            var targetIndex = Math.Clamp(index + (direction > 0 ? 1 : -1), 0, ordered.Count - 1);
            if (targetIndex == index)
            {
                return;
            }

            (ordered[index], ordered[targetIndex]) = (ordered[targetIndex], ordered[index]);

            await _configService.UpdateAsync(cfg =>
            {
                cfg.ModulePreferences = ordered.Select((m, i) => new ModulePreference
                {
                    ModuleId = m.Descriptor.ModuleId,
                    Enabled = m.Enabled,
                    Order = i
                }).ToList();
            }, ct).ConfigureAwait(false);

            lock (_lock)
            {
                for (int i = 0; i < ordered.Count; i++)
                {
                    if (_slots.TryGetValue(ordered[i].Descriptor.ModuleId, out var slot))
                    {
                        slot.Order = i;
                    }
                }
            }

            _logger.Information("模块顺序已调整: {ModuleId} -> 位置 {Index}", moduleId, targetIndex);
            _eventBus.Publish(new ModulesOrderChangedEvent());
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<IReadOnlyList<ModuleHealthReport>> CheckAllHealthAsync(CancellationToken ct = default)
    {
        var reports = new List<ModuleHealthReport>();
        List<ModuleSlot> snapshot;
        lock (_lock)
        {
            snapshot = _slots.Values.OrderBy(s => s.Order).ToList();
        }

        foreach (var slot in snapshot)
        {
            ModuleLifecycleState state;
            string? lastError;
            lock (_lock)
            {
                state = slot.State;
                lastError = slot.LastError;
            }

            ModuleHealthReport report;
            if (state == ModuleLifecycleState.Disabled)
            {
                report = new ModuleHealthReport
                {
                    ModuleId = slot.ModuleId,
                    Status = HealthStatus.Healthy,
                    Summary = LocText("health.module.disabled", "模块当前已停用")
                };
            }
            else if (state == ModuleLifecycleState.Faulted)
            {
                report = new ModuleHealthReport
                {
                    ModuleId = slot.ModuleId,
                    Status = HealthStatus.Unhealthy,
                    Summary = lastError ?? LocText("health.module.faulted", "模块处于故障状态")
                };
            }
            else
            {
                try
                {
                    report = await slot.Module.CheckHealthAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    report = new ModuleHealthReport
                    {
                        ModuleId = slot.ModuleId,
                        Status = HealthStatus.Unhealthy,
                        Summary = LocFormat("health.module.exception", "健康检查抛出异常: {0}", ex.Message)
                    };
                    _logger.Error(ex, "模块 {ModuleId} 健康检查异常", slot.ModuleId);
                }
            }

            lock (_lock)
            {
                slot.LastHealth = report;
            }
            reports.Add(report);

            if (report.Status != HealthStatus.Healthy)
            {
                _logger.Warning("模块健康状态告警: {ModuleId} -> {Status} ({Summary})",
                    slot.ModuleId, report.Status, report.Summary);
            }
        }

        return reports;
    }

    public async Task ShutdownAllAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            _configSub?.Dispose();
            _configSub = null;

            List<string> reverseOrder;
            lock (_lock)
            {
                reverseOrder = _bootOrder.Count > 0
                    ? _bootOrder.AsEnumerable().Reverse().ToList()
                    : _slots.Keys.Reverse().ToList();
            }

            foreach (var id in reverseOrder)
            {
                var slot = GetSlot(id);
                if (slot is null)
                {
                    continue;
                }

                ModuleLifecycleState state;
                bool isInitialized;
                lock (_lock)
                {
                    state = slot.State;
                    isInitialized = slot.IsInitialized;
                }

                var ctx = CreateContext(slot.ModuleId);
                if (state == ModuleLifecycleState.Running)
                {
                    try
                    {
                        await slot.Module.StopAsync(ctx, ct).ConfigureAwait(false);
                        TransitionState(slot, ModuleLifecycleState.Stopped, "宿主关闭");
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, "关闭阶段停止模块 {ModuleId} 失败", id);
                    }
                }

                if (isInitialized)
                {
                    try
                    {
                        await slot.Module.ShutdownAsync(ctx, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.Error(ex, "关闭阶段卸载模块 {ModuleId} 失败", id);
                    }
                }
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task<bool> BootSingleSlotAsync(ModuleSlot slot, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var ctx = CreateContext(slot.ModuleId);

        try
        {
            bool isConfigured;
            bool isInitialized;
            lock (_lock)
            {
                isConfigured = slot.IsConfigured;
                isInitialized = slot.IsInitialized;
            }

            if (!isConfigured)
            {
                slot.Module.ConfigureServices(_services, ctx);
                lock (_lock)
                {
                    slot.IsConfigured = true;
                }
                TransitionState(slot, ModuleLifecycleState.Configured);
            }

            if (!isInitialized)
            {
                await slot.Module.InitializeAsync(ctx, ct).ConfigureAwait(false);
                lock (_lock)
                {
                    slot.IsInitialized = true;
                }
                TransitionState(slot, ModuleLifecycleState.Initialized);
            }

            await slot.Module.StartAsync(ctx, ct).ConfigureAwait(false);
            sw.Stop();
            long elapsed = sw.ElapsedMilliseconds;
            lock (_lock)
            {
                slot.StartupDurationMs = elapsed;
                slot.LastError = null;
            }
            TransitionState(slot, ModuleLifecycleState.Running, $"启动耗时 {elapsed} ms");

            _logger.Information("模块已启动: {ModuleId} ({Name} v{Version}) 耗时 {Ms} ms",
                slot.ModuleId, slot.Module.Descriptor.DisplayName, slot.Module.Descriptor.Version, elapsed);
            return true;
        }
        catch (Exception ex)
        {
            sw.Stop();
            lock (_lock)
            {
                slot.StartupDurationMs = sw.ElapsedMilliseconds;
                slot.LastError = ex.Message;
            }
            TransitionState(slot, ModuleLifecycleState.Faulted, ex.Message);
            _logger.Error(ex, "模块 {ModuleId} ({Name}) 启动失败", slot.ModuleId, slot.Module.Descriptor.DisplayName);
            return false;
        }
    }

    private static List<string> TopologicalSort(
        List<ModuleSlot> pendingSlots,
        HashSet<string> allKnownIds,
        Dictionary<string, string> missingErrors,
        out List<string> cyclicIds)
    {
        var pendingIds = pendingSlots.Select(s => s.ModuleId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var inDegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hardEdges = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var s in pendingSlots)
        {
            inDegree[s.ModuleId] = 0;
            hardEdges[s.ModuleId] = new List<string>();
        }

        // 先检查缺失的强依赖（既不在已注册模块中，也不在本批次中）
        foreach (var s in pendingSlots)
        {
            var missing = s.Module.Descriptor.Dependencies.Where(d => !allKnownIds.Contains(d)).ToList();
            if (missing.Count > 0)
            {
                missingErrors[s.ModuleId] = $"缺少必需依赖模块: {string.Join(", ", missing)}";
            }
        }

        // 仅在 pending 集合内部建立 Kahn 拓扑边（已运行的阶段模块视为已满足前置条件）
        foreach (var s in pendingSlots)
        {
            if (missingErrors.ContainsKey(s.ModuleId))
            {
                continue;
            }

            foreach (var dep in s.Module.Descriptor.Dependencies.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (pendingIds.Contains(dep))
                {
                    hardEdges[dep].Add(s.ModuleId);
                    inDegree[s.ModuleId]++;
                }
            }
        }

        var ready = new Queue<string>(
            pendingSlots.Where(s => !missingErrors.ContainsKey(s.ModuleId) && inDegree[s.ModuleId] == 0)
                .OrderBy(s => s.Order)
                .ThenBy(s => s.Module.Descriptor.DefaultOrder)
                .Select(s => s.ModuleId));

        var result = new List<string>();
        while (ready.Count > 0)
        {
            var current = ready.Dequeue();
            result.Add(current);
            foreach (var next in hardEdges[current])
            {
                inDegree[next]--;
                if (inDegree[next] == 0)
                {
                    ready.Enqueue(next);
                }
            }
        }

        cyclicIds = pendingSlots
            .Where(s => !missingErrors.ContainsKey(s.ModuleId) && !result.Contains(s.ModuleId, StringComparer.OrdinalIgnoreCase))
            .Select(s => s.ModuleId)
            .ToList();

        if (result.Count > 1)
        {
            result = RefineWithOptionalDependencies(result, pendingSlots);
        }

        return result;
    }

    private static List<string> RefineWithOptionalDependencies(List<string> baseOrder, List<ModuleSlot> slots)
    {
        var map = slots.ToDictionary(s => s.ModuleId, StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>(baseOrder);

        for (int pass = 0; pass < ordered.Count; pass++)
        {
            bool changed = false;
            for (int i = 0; i < ordered.Count; i++)
            {
                var id = ordered[i];
                var slot = map[id];
                if (slot.Module.Descriptor.Dependencies.Count > 0)
                {
                    continue;
                }

                var earliestConsumer = -1;
                for (int j = 0; j < i; j++)
                {
                    var other = map[ordered[j]];
                    if (other.Module.Descriptor.OptionalDependencies.Contains(id, StringComparer.OrdinalIgnoreCase) &&
                        !slot.Module.Descriptor.OptionalDependencies.Contains(other.ModuleId, StringComparer.OrdinalIgnoreCase))
                    {
                        earliestConsumer = j;
                        break;
                    }
                }

                if (earliestConsumer >= 0)
                {
                    ordered.RemoveAt(i);
                    ordered.Insert(earliestConsumer, id);
                    changed = true;
                }
            }
            if (!changed) break;
        }

        return ordered;
    }

    private async Task PersistModuleEnabledAsync(string moduleId, bool enabled, int order, CancellationToken ct)
    {
        await _configService.UpdateAsync(cfg =>
        {
            var pref = cfg.ModulePreferences.FirstOrDefault(p => string.Equals(p.ModuleId, moduleId, StringComparison.OrdinalIgnoreCase));
            if (pref is null)
            {
                cfg.ModulePreferences.Add(new ModulePreference
                {
                    ModuleId = moduleId,
                    Enabled = enabled,
                    Order = order
                });
            }
            else
            {
                pref.Enabled = enabled;
            }
        }, ct).ConfigureAwait(false);
    }

    private ModuleSlot? GetSlot(string moduleId)
    {
        lock (_lock)
        {
            return _slots.TryGetValue(moduleId, out var slot) ? slot : null;
        }
    }

    private void SetSlotFaulted(string moduleId, string error)
    {
        var slot = GetSlot(moduleId);
        if (slot is null) return;
        lock (_lock)
        {
            slot.LastError = error;
        }
        TransitionState(slot, ModuleLifecycleState.Faulted, error);
    }

    private void TransitionState(ModuleSlot slot, ModuleLifecycleState newState, string? reason = null)
    {
        ModuleLifecycleState prev;
        lock (_lock)
        {
            prev = slot.State;
            slot.State = newState;
        }
        if (prev != newState)
        {
            _eventBus.Publish(new ModuleStateChangedEvent(slot.ModuleId, prev, newState, reason));
        }
    }

    private IModuleContext CreateContext(string moduleId)
    {
        var shortTag = moduleId.StartsWith("module.", StringComparison.OrdinalIgnoreCase)
            ? moduleId["module.".Length..]
            : moduleId;
        var capitalized = shortTag.Length > 0 ? char.ToUpperInvariant(shortTag[0]) + shortTag[1..] : shortTag;

        return new ModuleContext(
            services: _services,
            modules: this,
            eventBus: _eventBus,
            config: _configService,
            logger: _diagnostics.CreateZoneLogger(capitalized),
            dataDirectory: _dataDirectory,
            logDirectory: _logDirectory);
    }

    private sealed class ModuleSlot
    {
        public IWorkspaceModule Module { get; }
        public string ModuleId => Module.Descriptor.ModuleId;
        public ModuleLifecycleState State { get; set; }
        public bool Enabled { get; set; }
        public int Order { get; set; }
        public bool IsConfigured { get; set; }
        public bool IsInitialized { get; set; }
        public long StartupDurationMs { get; set; }
        public string? LastError { get; set; }
        public ModuleHealthReport? LastHealth { get; set; }

        public ModuleSlot(IWorkspaceModule module) => Module = module;
    }

    private sealed class ModuleContext : IModuleContext
    {
        public IServiceLocator Services { get; }
        public IModuleManager Modules { get; }
        public IEventBus EventBus { get; }
        public IWorkspaceConfigService Config { get; }
        public ILogger Logger { get; }
        public string DataDirectory { get; }
        public string LogDirectory { get; }

        public ModuleContext(
            IServiceLocator services,
            IModuleManager modules,
            IEventBus eventBus,
            IWorkspaceConfigService config,
            ILogger logger,
            string dataDirectory,
            string logDirectory)
        {
            Services = services;
            Modules = modules;
            EventBus = eventBus;
            Config = config;
            Logger = logger;
            DataDirectory = dataDirectory;
            LogDirectory = logDirectory;
        }
    }
}
