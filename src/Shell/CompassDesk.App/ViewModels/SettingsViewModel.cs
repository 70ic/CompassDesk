using System.Collections.ObjectModel;
using System.Diagnostics;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Mvvm;
using CompassDesk.App.Themes;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class EditableZoneItem : ObservableObject
{
    public string ZoneId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string IconGlyph { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public bool IsCoreZone { get; init; }
    public bool Enabled { get; set; }
    public int Order { get; set; }
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private readonly Action _onModulesChanged;

    private AppThemeMode _selectedTheme;
    private string _accentHex = "#3B82F6";
    private int _pollIntervalSeconds = 5;
    private string _statusMessage = string.Empty;

    public ObservableCollection<EditableZoneItem> Zones { get; } = new();
    public ObservableCollection<PluginRuntimeInfo> Plugins { get; } = new();
    public IReadOnlyList<AppThemeMode> ThemeModes { get; } = Enum.GetValues<AppThemeMode>();
    public IReadOnlyList<string> AccentPresets { get; } = new[] { "#3B82F6", "#10B981", "#8B5CF6", "#F59E0B", "#EC4899", "#06B6D4" };

    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }
    public string PluginDirectory => _host.PluginDirectory;
    public string DataDirectory => _host.DataDirectory;

    public AppThemeMode SelectedTheme
    {
        get => _selectedTheme;
        set
        {
            if (SetProperty(ref _selectedTheme, value))
            {
                ThemeManager.ApplyTheme(value, AccentHex);
                _ = _host.ConfigService.UpdateAsync(cfg => cfg.Theme = value);
                StatusMessage = $"已切换主题至 {value}。";
            }
        }
    }

    public string AccentHex
    {
        get => _accentHex;
        set
        {
            if (SetProperty(ref _accentHex, value))
            {
                ThemeManager.ApplyTheme(SelectedTheme, value);
                _ = _host.ConfigService.UpdateAsync(cfg => cfg.AccentHex = value);
                StatusMessage = $"已应用强调色 {value}。";
            }
        }
    }

    public int PollIntervalSeconds
    {
        get => _pollIntervalSeconds;
        set
        {
            var clamped = Math.Clamp(value, 1, 60);
            if (SetProperty(ref _pollIntervalSeconds, clamped))
            {
                _ = _host.ConfigService.UpdateAsync(cfg => cfg.ReminderCheckIntervalSeconds = clamped);
                StatusMessage = $"提醒检查间隔已更新为 {clamped} 秒。";
            }
        }
    }

    public RelayCommand SelectAccentCommand { get; }
    public AsyncRelayCommand ToggleZoneEnabledCommand { get; }
    public AsyncRelayCommand MoveZoneUpCommand { get; }
    public AsyncRelayCommand MoveZoneDownCommand { get; }
    public AsyncRelayCommand TogglePluginCommand { get; }
    public AsyncRelayCommand ReloadPluginsCommand { get; }
    public RelayCommand OpenPluginFolderCommand { get; }
    public RelayCommand OpenDataFolderCommand { get; }

    public SettingsViewModel(WorkspaceHost host, Action onModulesChanged)
    {
        _host = host;
        _onModulesChanged = onModulesChanged;

        var cfg = _host.ConfigService.Current;
        _selectedTheme = cfg.Theme;
        _accentHex = cfg.AccentHex;
        _pollIntervalSeconds = cfg.ReminderCheckIntervalSeconds;

        SelectAccentCommand = new RelayCommand(param =>
        {
            if (param is string hex)
            {
                AccentHex = hex;
            }
        });

        ToggleZoneEnabledCommand = new AsyncRelayCommand(async param =>
        {
            if (param is EditableZoneItem item)
            {
                var res = item.Enabled
                    ? await _host.ModuleManager.EnableAndStartModuleAsync(item.ZoneId)
                    : await _host.ModuleManager.StopAndDisableModuleAsync(item.ZoneId);
                RefreshZones();
                _onModulesChanged();
                StatusMessage = res.Message;
            }
        });

        MoveZoneUpCommand = new AsyncRelayCommand(async param =>
        {
            if (param is EditableZoneItem item)
            {
                await _host.ModuleManager.MoveModuleAsync(item.ZoneId, -1);
                RefreshZones();
                _onModulesChanged();
            }
        });

        MoveZoneDownCommand = new AsyncRelayCommand(async param =>
        {
            if (param is EditableZoneItem item)
            {
                await _host.ModuleManager.MoveModuleAsync(item.ZoneId, 1);
                RefreshZones();
                _onModulesChanged();
            }
        });

        TogglePluginCommand = new AsyncRelayCommand(async param =>
        {
            if (param is PluginRuntimeInfo info && _host.PluginHost is not null)
            {
                var enable = info.State == PluginLoadState.Disabled;
                await _host.PluginHost.SetPluginEnabledAsync(info.Manifest.Id, enable);
                if (_host.WayfinderService is not null)
                {
                    await _host.WayfinderService.RefreshSnapshotFromSourcesAsync();
                }
                RefreshPlugins();
                StatusMessage = $"插件「{info.Manifest.Name}」已{(enable ? "启用并重载" : "禁用")}。";
            }
        });

        ReloadPluginsCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.PluginHost is null)
            {
                StatusMessage = "插件扩展模块当前未运行，请先在「模块中心」启用。";
                return;
            }
            await _host.PluginHost.ReloadAllAsync();
            if (_host.WayfinderService is not null)
            {
                await _host.WayfinderService.RefreshSnapshotFromSourcesAsync();
            }
            RefreshPlugins();
            StatusMessage = $"已重新扫描并加载插件（共 {Plugins.Count} 个）。";
        });

        OpenPluginFolderCommand = new RelayCommand(() =>
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_host.PluginDirectory}\"") { UseShellExecute = true });
        });

        OpenDataFolderCommand = new RelayCommand(() =>
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_host.DataDirectory}\"") { UseShellExecute = true });
        });

        RefreshZones();
        RefreshPlugins();
    }

    public void RefreshZones()
    {
        Zones.Clear();
        foreach (var m in _host.ModuleManager.GetAllModules())
        {
            Zones.Add(new EditableZoneItem
            {
                ZoneId = m.Descriptor.ModuleId,
                DisplayName = m.Descriptor.DisplayName,
                IconGlyph = m.Descriptor.IconGlyph,
                Description = m.Descriptor.Description,
                IsCoreZone = m.Descriptor.IsCoreModule,
                Enabled = m.State == ModuleLifecycleState.Running,
                Order = m.Order
            });
        }
    }

    public void RefreshPlugins()
    {
        Plugins.Clear();
        if (_host.PluginHost is null) return;
        foreach (var p in _host.PluginHost.Plugins)
        {
            Plugins.Add(p);
        }
    }
}
