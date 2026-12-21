using System.Collections.ObjectModel;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

/// <summary>
/// 通用动态模块视图：为任意外部用户编写的 IWorkspaceModule 提供自动生成的侧边栏页面。
/// </summary>
public sealed class DynamicModuleViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private readonly string _moduleId;

    private string _displayName = string.Empty;
    private string _iconGlyph = "📦";
    private string _version = string.Empty;
    private string _description = string.Empty;
    private string _stateText = string.Empty;
    private string _healthSummary = string.Empty;
    private string _capabilitiesText = string.Empty;
    private string _actionFeedback = string.Empty;

    public ObservableCollection<ZoneContribution> Contributions { get; } = new();

    public string ModuleId => _moduleId;
    public string DisplayName { get => _displayName; set => SetProperty(ref _displayName, value); }
    public string IconGlyph { get => _iconGlyph; set => SetProperty(ref _iconGlyph, value); }
    public string Version { get => _version; set => SetProperty(ref _version, value); }
    public string Description { get => _description; set => SetProperty(ref _description, value); }
    public string StateText { get => _stateText; set => SetProperty(ref _stateText, value); }
    public string HealthSummary { get => _healthSummary; set => SetProperty(ref _healthSummary, value); }
    public string CapabilitiesText { get => _capabilitiesText; set => SetProperty(ref _capabilitiesText, value); }
    public string ActionFeedback { get => _actionFeedback; set => SetProperty(ref _actionFeedback, value); }

    public AsyncRelayCommand RunActionCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public DynamicModuleViewModel(WorkspaceHost host, string moduleId)
    {
        _host = host;
        _moduleId = moduleId;

        RunActionCommand = new AsyncRelayCommand(async param =>
        {
            if (param is PluginActionDescriptor action)
            {
                try
                {
                    var result = await action.ExecuteAsync(CancellationToken.None);
                    ActionFeedback = $"[{action.Label}] {result}";
                }
                catch (Exception ex)
                {
                    ActionFeedback = $"执行失败: {ex.Message}";
                }
            }
        });

        RefreshCommand = new RelayCommand(Refresh);
        Refresh();
    }

    public void Refresh()
    {
        var info = _host.ModuleManager.GetModule(_moduleId);
        if (info is not null)
        {
            DisplayName = info.Descriptor.DisplayName;
            IconGlyph = info.Descriptor.IconGlyph;
            Version = $"v{info.Descriptor.Version}";
            Description = info.Descriptor.Description;
            StateText = info.State.ToString();
            HealthSummary = info.LastHealth?.Summary ?? "暂无健康报告";
            CapabilitiesText = info.Descriptor.ProvidedCapabilities.Count > 0
                ? string.Join(" · ", info.Descriptor.ProvidedCapabilities)
                : "自定义模块";
        }

        Contributions.Clear();
        var matching = _host.ZoneContributions.GetContributions()
            .Where(c => string.Equals(c.ZoneId, _moduleId, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(c.PluginId, _moduleId, StringComparison.OrdinalIgnoreCase));
        foreach (var c in matching)
        {
            Contributions.Add(c);
        }
    }
}
