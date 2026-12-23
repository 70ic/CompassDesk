using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using CompassDesk.Contracts.Storage;
using Serilog;

namespace CompassDesk.Core.Config;

public sealed class WorkspaceConfigService : IWorkspaceConfigService
{
    private readonly string _configPath;
    private readonly IEventBus _eventBus;
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private WorkspaceConfig? _pendingEventConfig;
    private int _publishingEvent;
    private WorkspaceConfig _current;

    public string DataDirectory { get; }

    public WorkspaceConfig Current
    {
        get
        {
            lock (_lock)
            {
                return _current.Clone();
            }
        }
    }

    public WorkspaceConfigService(string dataDirectory, IEventBus eventBus, ILogger logger)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        Directory.CreateDirectory(DataDirectory);
        _configPath = Path.Combine(DataDirectory, "config.json");
        _eventBus = eventBus;
        _logger = logger;
        _current = CreateDefaultConfig();
    }

    public async Task LoadAsync(CancellationToken ct = default)
    {
        try
        {
            var loaded = await JsonFileStore.LoadAsync<WorkspaceConfig>(_configPath, ct).ConfigureAwait(false);
            if (loaded is null)
            {
                lock (_lock)
                {
                    _current = CreateDefaultConfig();
                }
                await SaveAsync(ct).ConfigureAwait(false);
                _logger.Information("首次启动，已生成默认模块化工作区配置: {Path}", _configPath);
                return;
            }

            loaded.ModulePreferences ??= new();
            loaded.ZonePreferences?.RemoveAll(z => string.IsNullOrWhiteSpace(z?.ZoneId));
            var migrated = MigrateFromLegacyIfNeeded(loaded);
            EnsureRequiredDefaults(loaded);
            lock (_lock)
            {
                _current = loaded;
            }

            if (migrated)
            {
                await SaveAsync(ct).ConfigureAwait(false);
                _logger.Information("已自动将 α0.1 旧版分区配置迁移为 α0.2 模块配置 (ModulePreferences)。");
            }

            _logger.Information("已加载工作区配置: 主题={Theme} 日志级别={Level} 模块偏好数={Modules} 索引目录数={Roots}",
                loaded.Theme, loaded.MinimumLogLevel, loaded.ModulePreferences.Count, loaded.WayfinderRoots.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.Error(ex, "读取配置文件 {Path} 失败，将回退至默认配置。", _configPath);
            lock (_lock)
            {
                _current = CreateDefaultConfig();
            }
        }
    }

    public async Task SaveAsync(CancellationToken ct = default)
    {
        WorkspaceConfig snapshot;
        await _saveGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_lock)
            {
                snapshot = _current.Clone();
            }

            await JsonFileStore.SaveAsync(_configPath, snapshot, ct).ConfigureAwait(false);
            Volatile.Write(ref _pendingEventConfig, snapshot);
        }
        finally
        {
            _saveGate.Release();
        }

        DrainConfigChangedEvents();
    }

    private void DrainConfigChangedEvents()
    {
        while (true)
        {
            if (Interlocked.CompareExchange(ref _publishingEvent, 1, 0) != 0)
            {
                return;
            }

            try
            {
                while (true)
                {
                    var next = Interlocked.Exchange(ref _pendingEventConfig, null);
                    if (next is null)
                    {
                        break;
                    }
                    _eventBus.Publish(new ConfigChangedEvent(next));
                }
            }
            finally
            {
                Volatile.Write(ref _publishingEvent, 0);
            }

            if (Volatile.Read(ref _pendingEventConfig) is null)
            {
                return;
            }
        }
    }

    public async Task UpdateAsync(Action<WorkspaceConfig> mutator, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        lock (_lock)
        {
            mutator(_current);
            EnsureRequiredDefaults(_current);
        }

        await SaveAsync(ct).ConfigureAwait(false);
    }

    public static WorkspaceConfig CreateDefaultConfig()
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        var roots = new List<WayfinderIndexRoot>();
        if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
        {
            roots.Add(new WayfinderIndexRoot
            {
                Id = "root.desktop",
                DisplayName = "桌面",
                RootPath = desktop,
                MaxDepth = 0,
                Enabled = true
            });
        }

        return new WorkspaceConfig
        {
            Theme = AppThemeMode.Dark,
            AccentHex = "#5B8AF0",
            DefaultModuleId = "module.overview",
            ReminderCheckIntervalSeconds = 5,
            MinimumLogLevel = "Information",
            ActiveFocusPresetId = "preset.pomodoro",
            FocusPresets = CreateDefaultFocusPresets(),
            ModulePreferences = CreateDefaultModulePreferences(),
            WayfinderRoots = roots
        };
    }

    private static bool MigrateFromLegacyIfNeeded(WorkspaceConfig cfg)
    {
        if (cfg.ZonePreferences is not { Count: > 0 } || cfg.ModulePreferences.Count > 0)
        {
            return false;
        }

        cfg.ModulePreferences = cfg.ZonePreferences
            .Select(z => new ModulePreference
            {
                ModuleId = z.ZoneId.StartsWith("zone.", StringComparison.OrdinalIgnoreCase)
                    ? "module." + z.ZoneId["zone.".Length..]
                    : z.ZoneId,
                Enabled = z.Enabled,
                Order = z.Order
            })
            .ToList();
        cfg.ZonePreferences = null;

        if (cfg.DefaultModuleId?.StartsWith("zone.", StringComparison.OrdinalIgnoreCase) == true)
        {
            cfg.DefaultModuleId = "module." + cfg.DefaultModuleId["zone.".Length..];
        }

        return true;
    }

    private static List<FocusPreset> CreateDefaultFocusPresets() => new()
    {
        new FocusPreset
        {
            Id = "preset.pomodoro",
            Name = "番茄 25 / 5",
            FocusMinutes = 25,
            ShortBreakMinutes = 5,
            LongBreakMinutes = 15,
            CyclesBeforeLongBreak = 4,
            SuppressReminderPopups = true
        },
        new FocusPreset
        {
            Id = "preset.deepwork",
            Name = "长专注 50 / 10",
            FocusMinutes = 50,
            ShortBreakMinutes = 10,
            LongBreakMinutes = 20,
            CyclesBeforeLongBreak = 2,
            SuppressReminderPopups = true
        },
        new FocusPreset
        {
            Id = "preset.sprint",
            Name = "短专注 15 / 3",
            FocusMinutes = 15,
            ShortBreakMinutes = 3,
            LongBreakMinutes = 10,
            CyclesBeforeLongBreak = 4,
            SuppressReminderPopups = false
        }
    };

    private static List<ModulePreference> CreateDefaultModulePreferences() => new()
    {
        new() { ModuleId = "module.overview", Enabled = true, Order = 0 },
        new() { ModuleId = "module.reminders", Enabled = true, Order = 1 },
        new() { ModuleId = "module.focus", Enabled = true, Order = 2 },
        new() { ModuleId = "module.wayfinder", Enabled = true, Order = 3 },
        new() { ModuleId = "module.desktopcards", Enabled = true, Order = 4 },
        new() { ModuleId = "module.plugins", Enabled = true, Order = 5 },
        new() { ModuleId = "module.modules", Enabled = true, Order = 6 },
        new() { ModuleId = "module.diagnostics", Enabled = true, Order = 7 },
        new() { ModuleId = "module.settings", Enabled = true, Order = 8 }
    };

    private static void EnsureRequiredDefaults(WorkspaceConfig cfg)
    {
        cfg.DisabledPluginIds ??= new();
        cfg.ExtraPluginDirectories ??= new();
        cfg.ModulePreferences ??= new();
        cfg.FocusPresets ??= new();
        cfg.WayfinderRoots ??= new();
        cfg.FocusPresets.RemoveAll(p => string.IsNullOrWhiteSpace(p?.Id));
        cfg.WayfinderRoots.RemoveAll(r => r is null);
        foreach (var root in cfg.WayfinderRoots)
        {
            root.IncludeExtensions ??= new();
            root.ExcludeDirectories ??= new WayfinderIndexRoot().ExcludeDirectories;
        }

        // 模块按 ID 忽略大小写查找；重复偏好只保留第一条。
        var moduleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        cfg.ModulePreferences.RemoveAll(m => string.IsNullOrWhiteSpace(m?.ModuleId) || !moduleIds.Add(m.ModuleId));

        if (cfg.ReminderCheckIntervalSeconds < 1)
        {
            cfg.ReminderCheckIntervalSeconds = 5;
        }

        if (cfg.FocusPresets.Count == 0)
        {
            cfg.FocusPresets = CreateDefaultFocusPresets();
        }

        if (string.IsNullOrWhiteSpace(cfg.ActiveFocusPresetId) ||
            cfg.FocusPresets.All(p => p.Id != cfg.ActiveFocusPresetId))
        {
            cfg.ActiveFocusPresetId = cfg.FocusPresets[0].Id;
        }

        foreach (var def in CreateDefaultModulePreferences())
        {
            if (moduleIds.Add(def.ModuleId))
            {
                cfg.ModulePreferences.Add(def);
            }
        }

        if (string.IsNullOrWhiteSpace(cfg.DefaultModuleId))
        {
            cfg.DefaultModuleId = "module.overview";
        }

        if (string.IsNullOrWhiteSpace(cfg.MinimumLogLevel))
        {
            cfg.MinimumLogLevel = "Information";
        }
    }
}
