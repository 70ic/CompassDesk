using CompassDesk.Contracts;
using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;

namespace CompassDesk.Module.DesktopCards;

public sealed class DesktopCardsModule : IWorkspaceModule
{
    private DesktopCardService? _service;
    private ILocalizationService? _localization;

    public ModuleDescriptor Descriptor { get; } = new()
    {
        ModuleId = "module.desktopcards",
        DisplayName = "桌面卡片",
        Version = AppMetadata.DisplayVersion,
        Category = ModuleCategory.Productivity,
        Description = "桌面毛玻璃信息卡片与插件卡片注册宿主",
        IconGlyph = "\uE80A",
        DefaultOrder = 4,
        IsCoreModule = false,
        Dependencies = Array.Empty<string>(),
        OptionalDependencies = Array.Empty<string>(),
        ProvidedCapabilities = new[] { "IDesktopCardService", "IDesktopCardRegistry", "DesktopWidgets" }
    };

    public void ConfigureServices(IServiceRegistry services, IModuleContext context)
    {
        _localization = context.Services.GetService<ILocalizationService>();
        var registry = context.Services.GetService<IDesktopCardRegistry>();
        _service = new DesktopCardService(context.DataDirectory, context.EventBus, context.Logger, _localization, registry);
        services.RegisterSingleton<IDesktopCardService>(_service);
    }

    public async Task InitializeAsync(IModuleContext context, CancellationToken ct = default)
    {
        _localization ??= context.Services.GetService<ILocalizationService>();
        if (_service is not null)
        {
            await _service.InitializeAsync(ct).ConfigureAwait(false);
        }
    }

    public Task StartAsync(IModuleContext context, CancellationToken ct = default) => Task.CompletedTask;

    public Task StopAsync(IModuleContext context, CancellationToken ct = default) => Task.CompletedTask;

    public Task ShutdownAsync(IModuleContext context, CancellationToken ct = default)
    {
        _service?.Dispose();
        _service = null;
        return Task.CompletedTask;
    }

    public Task<ModuleHealthReport> CheckHealthAsync(CancellationToken ct = default)
    {
        if (_service is null)
        {
            return Task.FromResult(new ModuleHealthReport
            {
                ModuleId = Descriptor.ModuleId,
                Status = HealthStatus.Unhealthy,
                Summary = _localization?.Get("health.desktopcards.uninit") ?? "DesktopCardService 未初始化"
            });
        }

        var all = _service.GetAll();
        var visible = all.Count(c => c.IsVisible);
        var providers = _service.GetRegisteredProviders().Count;
        return Task.FromResult(new ModuleHealthReport
        {
            ModuleId = Descriptor.ModuleId,
            Status = HealthStatus.Healthy,
            Summary = _localization?.Format("health.desktopcards.ok", visible, all.Count) ?? $"显示中 {visible} / 共 {all.Count}",
            Details = new Dictionary<string, string>
            {
                ["VisibleCount"] = visible.ToString(),
                ["TotalCount"] = all.Count.ToString(),
                ["ProviderCount"] = providers.ToString()
            }
        });
    }
}
