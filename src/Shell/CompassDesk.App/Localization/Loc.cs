using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.Localization;

public sealed record LocalizedOption<T>(T Value, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// WPF binding bridge for ILocalizationService.
/// Bind in XAML using: Text="{Binding [some.key], Source={x:Static loc:Loc.Instance}}"
/// Automatically updates all bindings live on language switch without restarting.
/// </summary>
public sealed class Loc : INotifyPropertyChanged
{
    public static Loc Instance { get; } = new();

    private ILocalizationService? _service;
    private Dispatcher? _dispatcher;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string this[string key] => T(key);

    public string CurrentLanguage => _service?.CurrentLanguage ?? "zh-CN";

    public void Attach(ILocalizationService service, Dispatcher? dispatcher = null)
    {
        if (_service is not null)
        {
            _service.LanguageChanged -= OnServiceLanguageChanged;
        }

        _service = service;
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher;
        _service.LanguageChanged += OnServiceLanguageChanged;
        RaiseAllChanged();
    }

    public void NotifyChanged() => RaiseAllChanged();

    private void OnServiceLanguageChanged(string _) => RaiseAllChanged();

    private void RaiseAllChanged()
    {
        var handler = PropertyChanged;
        if (handler is null) return;

        void Raise()
        {
            handler(this, new PropertyChangedEventArgs("Item[]"));
            handler(this, new PropertyChangedEventArgs(nameof(CurrentLanguage)));
        }

        var d = _dispatcher ?? Application.Current?.Dispatcher;
        if (d is not null && !d.HasShutdownStarted && !d.HasShutdownFinished && !d.CheckAccess())
        {
            d.InvokeAsync(Raise);
        }
        else
        {
            Raise();
        }
    }

    public static string T(string key) =>
        Instance._service is not null ? Instance._service.Get(key) : key;

    public static string F(string key, params object[] args) =>
        Instance._service is not null ? Instance._service.Format(key, args) : key;

    public static string Enum<TEnum>(string prefix, TEnum value) where TEnum : struct, System.Enum
    {
        var key = $"enum.{prefix}.{value}";
        return Instance._service is not null && Instance._service.TryGet(key, out var text)
            ? text
            : value.ToString();
    }

    public static string ModuleName(string moduleId, string fallback)
    {
        var key = $"module.{moduleId}.name";
        return Instance._service is not null && Instance._service.TryGet(key, out var text)
            ? text
            : fallback;
    }

    public static string ModuleDesc(string moduleId, string fallback)
    {
        var key = $"module.{moduleId}.desc";
        return Instance._service is not null && Instance._service.TryGet(key, out var text)
            ? text
            : fallback;
    }

    public static string PluginName(string pluginId, string fallback)
    {
        var key = $"plugin.{pluginId}.name";
        return Instance._service is not null && Instance._service.TryGet(key, out var text)
            ? text
            : fallback;
    }

    public static string PluginDesc(string pluginId, string fallback)
    {
        var key = $"plugin.{pluginId}.desc";
        return Instance._service is not null && Instance._service.TryGet(key, out var text)
            ? text
            : fallback;
    }

    public static string PresetName(FocusPreset preset)
    {
        var key = $"preset.{preset.Id}.name";
        return Instance._service is not null && Instance._service.TryGet(key, out var text)
            ? text
            : preset.Name;
    }
}
