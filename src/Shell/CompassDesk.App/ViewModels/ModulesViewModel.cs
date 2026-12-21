using System.Collections.ObjectModel;
using CompassDesk.App.Bootstrap;
using CompassDesk.App.Mvvm;
using CompassDesk.Contracts.Models;

namespace CompassDesk.App.ViewModels;

public sealed class ModuleCardViewModel
{
    public ModuleRuntimeInfo Info { get; }
    public string ModuleId => Info.Descriptor.ModuleId;
    public string DisplayName => Info.Descriptor.DisplayName;
    public string IconGlyph => Info.Descriptor.IconGlyph;
    public string Version => Info.Descriptor.Version;
    public ModuleCategory Category => Info.Descriptor.Category;
    public string Description => Info.Descriptor.Description;
    public ModuleLifecycleState State => Info.State;
    public bool IsCoreModule => Info.Descriptor.IsCoreModule;
    public bool IsRunning => Info.State == ModuleLifecycleState.Running;
    public string ToggleButtonLabel => IsCoreModule ? "核心必选" : (IsRunning ? "停用模块" : "启用启动");
    public string StartupText => $"{Info.StartupDurationMs} ms";
    public string DependenciesText => Info.Descriptor.Dependencies.Count > 0
        ? string.Join(", ", Info.Descriptor.Dependencies)
        : "无强依赖";
    public string OptionalDepsText => Info.Descriptor.OptionalDependencies.Count > 0
        ? string.Join(", ", Info.Descriptor.OptionalDependencies)
        : "无";
    public string CapabilitiesText => Info.Descriptor.ProvidedCapabilities.Count > 0
        ? string.Join(", ", Info.Descriptor.ProvidedCapabilities)
        : "界面/基础设施";
    public string HealthBadge => Info.LastHealth?.Status.ToString() ?? "未检";
    public string HealthSummary => Info.LastHealth?.Summary ?? "点击右上角「全模块健康自检」获取最新诊断";
    public string? LastError => Info.LastError;

    public ModuleCardViewModel(ModuleRuntimeInfo info) => Info = info;
}

public sealed class ModulesViewModel : ObservableObject
{
    private readonly WorkspaceHost _host;
    private string _statusMessage = "可在运行期直接热启停非核心模块，系统会自动校验强依赖并同步刷新导航栏与跨模块服务。";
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
            StatusMessage = $"健康自检完成：Healthy {healthy} · Degraded {degraded} · Unhealthy {unhealthy}。";
            Refresh();
        });

        RefreshCommand = new RelayCommand(Refresh);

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
        ServicesSummary = $"已注册内核服务 ({_host.Services.GetRegisteredServiceNames().Count})：{string.Join(" · ", _host.Services.GetRegisteredServiceNames())}";
    }
}
