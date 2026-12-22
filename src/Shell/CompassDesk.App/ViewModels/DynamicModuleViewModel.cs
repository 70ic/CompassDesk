using System.Collections.ObjectModel;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

/// <summary>
/// Generic dynamic module view for any external user IWorkspaceModule.
/// </summary>
public sealed class DynamicModuleViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private readonly string _moduleId;

    private string _displayName = string.Empty;
    private string _iconGlyph = "\uE74C";
    private string _versionLine = string.Empty;
    private string _moduleIdLine = string.Empty;
    private string _description = string.Empty;
    private string _stateText = string.Empty;
    private string _healthLine = string.Empty;
    private string _capabilitiesLine = string.Empty;
    private string _actionFeedback = string.Empty;

    public ObservableCollection<ZoneContribution> Contributions { get; } = new();

    public string ModuleId => _moduleId;
    public string DisplayName { get => _displayName; set => SetProperty(ref _displayName, value); }
    public string IconGlyph { get => _iconGlyph; set => SetProperty(ref _iconGlyph, value); }
    public string VersionLine { get => _versionLine; set => SetProperty(ref _versionLine, value); }
    public string ModuleIdLine { get => _moduleIdLine; set => SetProperty(ref _moduleIdLine, value); }
    public string Description { get => _description; set => SetProperty(ref _description, value); }
    public string StateText { get => _stateText; set => SetProperty(ref _stateText, value); }
    public string HealthLine { get => _healthLine; set => SetProperty(ref _healthLine, value); }
    public string CapabilitiesLine { get => _capabilitiesLine; set => SetProperty(ref _capabilitiesLine, value); }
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
                    ActionFeedback = Loc.F("dynamic.msg.actionFailed", ex.Message);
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
            DisplayName = Loc.ModuleName(info.Descriptor.ModuleId, info.Descriptor.DisplayName);
            IconGlyph = info.Descriptor.IconGlyph;
            ModuleIdLine = Loc.F("dynamic.label.moduleId", _moduleId);
            VersionLine = Loc.F("dynamic.label.version", $"v{info.Descriptor.Version}");
            Description = Loc.ModuleDesc(info.Descriptor.ModuleId, info.Descriptor.Description);
            StateText = Loc.Enum("moduleState", info.State);
            var healthSummary = info.LastHealth?.Summary ?? Loc.T("dynamic.health.none");
            HealthLine = Loc.F("dynamic.label.health", healthSummary);
            var caps = info.Descriptor.ProvidedCapabilities.Count > 0
                ? string.Join(" · ", info.Descriptor.ProvidedCapabilities)
                : Loc.T("dynamic.capabilities.default");
            CapabilitiesLine = Loc.F("dynamic.label.capabilities", caps);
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
