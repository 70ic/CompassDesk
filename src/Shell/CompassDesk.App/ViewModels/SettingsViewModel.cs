using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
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
    public bool IsOptionalZone => !IsCoreZone;
    public bool Enabled { get; set; }
    public int Order { get; set; }
}

public sealed class AccentSwatchItem : ObservableObject
{
    private bool _isSelected;
    public string Hex { get; init; } = string.Empty;
    public Brush Brush { get; init; } = Brushes.DodgerBlue;

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class PluginRowViewModel
{
    public PluginRuntimeInfo Info { get; }
    public string DisplayName { get; }
    public string Description { get; }
    public string VersionText => $"v{Info.Manifest.Version}";
    public string TierText { get; }
    public string StateText { get; }
    public bool IsDisabled => Info.State == PluginLoadState.Disabled;
    public string ToggleActionLabel { get; }
    public string? ErrorMessage => Info.ErrorMessage;

    public PluginRowViewModel(PluginRuntimeInfo info)
    {
        Info = info;
        DisplayName = Loc.PluginName(info.Manifest.Id, info.Manifest.Name);
        Description = Loc.PluginDesc(info.Manifest.Id, info.Manifest.Description);
        TierText = Loc.Enum("tier", info.Tier);
        StateText = Loc.Enum("pluginState", info.State);
        ToggleActionLabel = Loc.T(IsDisabled ? "common.enable" : "common.disable");
    }
}

public sealed class SettingsViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private readonly Action _onModulesChanged;
    private bool _suppressSelectionEvents;

    private AppThemeMode _selectedTheme;
    private LocalizedOption<AppThemeMode>? _selectedThemeOption;
    private LanguageOption? _selectedLanguageOption;
    private LocalizedOption<string>? _selectedDefaultModuleOption;
    private string _accentHex = "#5B8AF0";
    private int _pollIntervalSeconds = 5;
    private string _statusMessage = string.Empty;

    private static readonly string[] AccentHexPresets = { "#5B8AF0", "#4DAE7A", "#D49B4B", "#CF5E66", "#479BA6", "#9AA1AE" };

    public BatchObservableCollection<EditableZoneItem> Zones { get; } = new();
    public BatchObservableCollection<PluginRowViewModel> PluginRows { get; } = new();
    public ObservableCollection<LanguageOption> AvailableLanguages { get; } = new();
    public ObservableCollection<LocalizedOption<AppThemeMode>> ThemeOptions { get; } = new();
    public ObservableCollection<LocalizedOption<string>> DefaultModuleOptions { get; } = new();
    public ObservableCollection<AccentSwatchItem> AccentSwatches { get; } = new();

    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }
    public string PluginDirectory => _host.PluginDirectory;
    public string DataDirectory => _host.DataDirectory;
    public string TranslateDirectory => _host.TranslateDirectory;

    public LanguageOption? SelectedLanguageOption
    {
        get => _selectedLanguageOption;
        set
        {
            if (SetProperty(ref _selectedLanguageOption, value) && value is not null && !_suppressSelectionEvents)
            {
                if (_host.Localization.SetLanguage(value.Code))
                {
                    SaveConfigFireAndForget(cfg => cfg.Language = value.Code, "语言");
                    StatusMessage = Loc.F("settings.msg.languageChanged", value.DisplayName);
                }
            }
        }
    }

    public LocalizedOption<AppThemeMode>? SelectedThemeOption
    {
        get => _selectedThemeOption;
        set
        {
            if (SetProperty(ref _selectedThemeOption, value) && value is not null && !_suppressSelectionEvents)
            {
                _selectedTheme = value.Value;
                ThemeManager.ApplyTheme(value.Value, AccentHex);
                SaveConfigFireAndForget(cfg => cfg.Theme = value.Value, "主题");
                StatusMessage = Loc.F("settings.msg.themeChanged", value.Label);
            }
        }
    }

    public void ToggleTheme()
    {
        var next = _selectedTheme == AppThemeMode.Dark ? AppThemeMode.Light : AppThemeMode.Dark;
        var opt = ThemeOptions.FirstOrDefault(o => o.Value == next);
        if (opt is not null)
        {
            SelectedThemeOption = opt;
            return;
        }

        _selectedTheme = next;
        ThemeManager.ApplyTheme(next, AccentHex);
        SaveConfigFireAndForget(cfg => cfg.Theme = next, "主题");
        StatusMessage = Loc.F("settings.msg.themeChanged", Loc.Enum("theme", next));
    }

    public LocalizedOption<string>? SelectedDefaultModuleOption
    {
        get => _selectedDefaultModuleOption;
        set
        {
            if (SetProperty(ref _selectedDefaultModuleOption, value) && value is not null && !_suppressSelectionEvents)
            {
                SaveConfigFireAndForget(cfg => cfg.DefaultModuleId = value.Value, "默认模块");
                StatusMessage = Loc.F("settings.msg.defaultModuleChanged", value.Label);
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
                UpdateSwatchSelection(value);
                ThemeManager.ApplyTheme(_selectedTheme, value);
                SaveConfigFireAndForget(cfg => cfg.AccentHex = value, "强调色");
                StatusMessage = Loc.F("settings.msg.accentChanged", value);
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
                SaveConfigFireAndForget(cfg => cfg.ReminderCheckIntervalSeconds = clamped, "提醒轮询间隔");
                StatusMessage = Loc.F("settings.msg.pollChanged", clamped);
            }
        }
    }

    public RelayCommand SelectAccentCommand { get; }
    public RelayCommand ReloadLanguagesCommand { get; }
    public RelayCommand OpenTranslateFolderCommand { get; }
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

        foreach (var hex in AccentHexPresets)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            AccentSwatches.Add(new AccentSwatchItem
            {
                Hex = hex,
                Brush = brush,
                IsSelected = string.Equals(hex, _accentHex, StringComparison.OrdinalIgnoreCase)
            });
        }

        SelectAccentCommand = new RelayCommand(param =>
        {
            if (param is string hex)
            {
                AccentHex = hex;
            }
        });

        ReloadLanguagesCommand = new RelayCommand(() =>
        {
            _host.Localization.ReloadAvailableLanguages();
            RefreshLanguageOptions();
            Loc.Instance.NotifyChanged();
            StatusMessage = Loc.F("settings.msg.languagesReloaded", AvailableLanguages.Count);
        });

        OpenTranslateFolderCommand = new RelayCommand(() => OpenFolderSafe(_host.TranslateDirectory, "语言目录"));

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
                RefreshPlugins();
                var localizedName = Loc.PluginName(info.Manifest.Id, info.Manifest.Name);
                StatusMessage = Loc.F(enable ? "settings.msg.pluginEnabled" : "settings.msg.pluginDisabled", localizedName);
            }
        });

        ReloadPluginsCommand = new AsyncRelayCommand(async () =>
        {
            if (_host.PluginHost is null)
            {
                StatusMessage = Loc.T("settings.msg.pluginHostStopped");
                return;
            }
            await _host.PluginHost.ReloadAllAsync();
            RefreshPlugins();
            StatusMessage = Loc.F("settings.msg.pluginsReloaded", PluginRows.Count);
        });

        OpenPluginFolderCommand = new RelayCommand(() => OpenFolderSafe(_host.PluginDirectory, "插件目录"));

        OpenDataFolderCommand = new RelayCommand(() => OpenFolderSafe(_host.DataDirectory, "数据目录"));

        RefreshLanguageOptions();
        RefreshThemeOptions();
        RefreshZones();
        RefreshPlugins();
    }

    private void SaveConfigFireAndForget(Action<WorkspaceConfig> mutator, string label)
    {
        _ = _host.ConfigService.UpdateAsync(mutator)
            .ContinueWith(t => _host.HostLogger.Warning(t.Exception?.GetBaseException(), "保存设置({Label})失败。", label),
                TaskContinuationOptions.OnlyOnFaulted);
    }

    private void OpenFolderSafe(string path, string label)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _host.HostLogger.Warning(ex, "打开{Label}失败: {Path}", label, path);
            StatusMessage = ex.Message;
        }
    }

    private void UpdateSwatchSelection(string hex)
    {
        foreach (var sw in AccentSwatches)
        {
            sw.IsSelected = string.Equals(sw.Hex, hex, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void RefreshLanguage()
    {
        RefreshLanguageOptions();
        RefreshThemeOptions();
        RefreshZones();
        RefreshPlugins();
    }

    public void RefreshLanguageOptions()
    {
        _suppressSelectionEvents = true;
        try
        {
            var currentCode = _host.Localization.CurrentLanguage;
            AvailableLanguages.Clear();
            foreach (var lang in _host.Localization.AvailableLanguages)
            {
                AvailableLanguages.Add(lang);
            }
            _selectedLanguageOption = AvailableLanguages.FirstOrDefault(l => string.Equals(l.Code, currentCode, StringComparison.OrdinalIgnoreCase))
                                      ?? AvailableLanguages.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedLanguageOption));
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private void RefreshThemeOptions()
    {
        _suppressSelectionEvents = true;
        try
        {
            ThemeOptions.Clear();
            foreach (var mode in Enum.GetValues<AppThemeMode>())
            {
                ThemeOptions.Add(new LocalizedOption<AppThemeMode>(mode, Loc.Enum("theme", mode)));
            }
            _selectedThemeOption = ThemeOptions.FirstOrDefault(t => t.Value == _selectedTheme) ?? ThemeOptions.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedThemeOption));
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    public void RefreshZones()
    {
        _suppressSelectionEvents = true;
        try
        {
            var zones = new List<EditableZoneItem>();
            DefaultModuleOptions.Clear();
            var defaultId = _host.ConfigService.Current.DefaultModuleId;

            foreach (var m in _host.ModuleManager.GetAllModules())
            {
                var localizedName = Loc.ModuleName(m.Descriptor.ModuleId, m.Descriptor.DisplayName);
                var localizedDesc = Loc.ModuleDesc(m.Descriptor.ModuleId, m.Descriptor.Description);

                zones.Add(new EditableZoneItem
                {
                    ZoneId = m.Descriptor.ModuleId,
                    DisplayName = localizedName,
                    IconGlyph = m.Descriptor.IconGlyph,
                    Description = localizedDesc,
                    IsCoreZone = m.Descriptor.IsCoreModule,
                    Enabled = m.State == ModuleLifecycleState.Running,
                    Order = m.Order
                });

                DefaultModuleOptions.Add(new LocalizedOption<string>(m.Descriptor.ModuleId, localizedName));
            }
            Zones.ReplaceAll(zones);

            _selectedDefaultModuleOption = DefaultModuleOptions.FirstOrDefault(o => string.Equals(o.Value, defaultId, StringComparison.OrdinalIgnoreCase))
                                           ?? DefaultModuleOptions.FirstOrDefault();
            OnPropertyChanged(nameof(SelectedDefaultModuleOption));
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    public void RefreshPlugins()
    {
        if (_host.PluginHost is null)
        {
            PluginRows.ReplaceAll(Array.Empty<PluginRowViewModel>());
            return;
        }
        PluginRows.ReplaceAll(_host.PluginHost.Plugins.Select(p => new PluginRowViewModel(p)));
    }
}
