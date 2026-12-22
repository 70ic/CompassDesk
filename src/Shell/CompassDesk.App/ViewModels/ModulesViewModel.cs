using System.Collections.ObjectModel;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Localization;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class ModuleCardViewModel
{
    public ModuleRuntimeInfo Info { get; }
    public string ModuleId => Info.Descriptor.ModuleId;
    public string DisplayName { get; }
    public string IconGlyph => Info.Descriptor.IconGlyph;
    public string Version => Info.Descriptor.Version;
    public ModuleCategory Category => Info.Descriptor.Category;
    public string Description { get; }
    public ModuleLifecycleState State => Info.State;
    public string StateLabel { get; }
    public bool IsCoreModule => Info.Descriptor.IsCoreModule;
    public bool IsRunning => Info.State == ModuleLifecycleState.Running;
    public string ToggleButtonLabel { get; }
    public string StartupText => $"{Info.StartupDurationMs} ms";
    public string DependenciesText { get; }
    public string OptionalDepsText { get; }
    public string CapabilitiesText { get; }
    public string HealthBadge { get; }
    public string HealthSummary { get; }
    public string? LastError => Info.LastError;

    public ModuleCardViewModel(ModuleRuntimeInfo info)
    {
        Info = info;
        DisplayName = Loc.ModuleName(info.Descriptor.ModuleId, info.Descriptor.DisplayName);
        Description = Loc.ModuleDesc(info.Descriptor.ModuleId, info.Descriptor.Description);
        StateLabel = Loc.Enum("moduleState", info.State);
        ToggleButtonLabel = IsCoreModule
            ? Loc.T("modules.btn.coreRequired")
            : Loc.T(IsRunning ? "modules.btn.disable" : "modules.btn.enable");
        DependenciesText = info.Descriptor.Dependencies.Count > 0
            ? string.Join(", ", info.Descriptor.Dependencies)
            : Loc.T("modules.deps.none");
        OptionalDepsText = info.Descriptor.OptionalDependencies.Count > 0
            ? string.Join(", ", info.Descriptor.OptionalDependencies)
            : Loc.T("common.none");
        CapabilitiesText = info.Descriptor.ProvidedCapabilities.Count > 0
            ? string.Join(", ", info.Descriptor.ProvidedCapabilities)
            : Loc.T("modules.capabilities.default");
        HealthBadge = info.LastHealth is not null
            ? Loc.Enum("health", info.LastHealth.Status)
            : Loc.T("enum.health.Unchecked");
        HealthSummary = info.LastHealth?.Summary ?? Loc.T("modules.health.defaultSummary");
    }
}

public sealed class ModulesViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private string _statusMessage = Loc.T("modules.msg.default");
    private string _servicesSummary = string.Empty;
    private int _runningCount;
    private int _totalCount;

    public ObservableCollection<ModuleCardViewModel> Modules { get; } = new();

    public string StatusMessage { get => _statusMessage; set => SetProperty(ref _statusMessage, value); }
    public string ServicesSummary { get => _servicesSummary; set => SetProperty(ref _servicesSummary, value); }
    public int RunningCount { get => _runningCount; set => SetProperty(ref _runningCount, value); }
    public int TotalCount { get => _totalCount; set => SetProperty(ref _totalCount, value); }

    public AsyncRelayCommand ToggleModuleCommand { get; }
    public AsyncRelayCommand MoveUpCommand { get; }
    public AsyncRelayCommand MoveDownCommand { get; }
    public AsyncRelayCommand RunHealthCheckCommand { get; }
    public RelayCommand RefreshCommand { get; }

    public ModulesViewModel(WorkspaceHost host)
    {
        _host = host;

        ToggleModuleCommand = new AsyncRelayCommand(async param =>
        {
            if (param is ModuleCardViewModel card)
            {
                var result = card.IsRunning
                    ? await _host.ModuleManager.StopAndDisableModuleAsync(card.ModuleId)
                    : await _host.ModuleManager.EnableAndStartModuleAsync(card.ModuleId);
                StatusMessage = result.Message;
                Refresh();
            }
        });

        MoveUpCommand = new AsyncRelayCommand(async param =>
        {
            if (param is ModuleCardViewModel card)
            {
                await _host.ModuleManager.MoveModuleAsync(card.ModuleId, -1);
                Refresh();
            }
        });

        MoveDownCommand = new AsyncRelayCommand(async param =>
        {
            if (param is ModuleCardViewModel card)
            {
                await _host.ModuleManager.MoveModuleAsync(card.ModuleId, 1);
                Refresh();
            }
        });

        RunHealthCheckCommand = new AsyncRelayCommand(async () =>
        {
            var reports = await _host.ModuleManager.CheckAllHealthAsync();
            var healthy = reports.Count(r => r.Status == HealthStatus.Healthy);
            var degraded = reports.Count(r => r.Status == HealthStatus.Degraded);
            var unhealthy = reports.Count(r => r.Status == HealthStatus.Unhealthy);
            StatusMessage = Loc.F("modules.msg.healthDone", healthy, degraded, unhealthy);
            Refresh();
        });

        RefreshCommand = new RelayCommand(Refresh);

        Refresh();
    }

    public void RefreshLanguage()
    {
        StatusMessage = Loc.T("modules.msg.default");
        _ = _host.ModuleManager.CheckAllHealthAsync().ContinueWith(_ => Refresh(), TaskScheduler.FromCurrentSynchronizationContext());
        Refresh();
    }

    public void Refresh()
    {
        var list = _host.ModuleManager.GetAllModules();
        Modules.Clear();
        foreach (var info in list)
        {
            Modules.Add(new ModuleCardViewModel(info));
        }

        TotalCount = list.Count;
        RunningCount = list.Count(m => m.State == ModuleLifecycleState.Running);
        var serviceNames = _host.Services.GetRegisteredServiceNames();
        ServicesSummary = Loc.F("modules.msg.servicesSummary", serviceNames.Count, string.Join(" · ", serviceNames));
    }
}
