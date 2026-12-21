using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Models;
using Serilog;

namespace CompassDesk.Core.Modularity;

public sealed class ZoneContributionRegistry : IZoneContributionRegistry
{
    private readonly object _lock = new();
    private readonly List<ZoneContribution> _contributions = new();
    private readonly ILogger _logger;

    public ZoneContributionRegistry(ILogger logger)
    {
        _logger = logger;
    }

    public void RegisterContribution(ZoneContribution contribution)
    {
        ArgumentNullException.ThrowIfNull(contribution);
        lock (_lock)
        {
            _contributions.RemoveAll(c => c.PluginId == contribution.PluginId && c.ZoneId == contribution.ZoneId);
            _contributions.Add(contribution);
        }

        _logger.Information("插件 {PluginId} 注册了扩展卡片: {Title} ({ZoneId})",
            contribution.PluginId, contribution.Title, contribution.ZoneId);
    }

    public void UnregisterByPlugin(string pluginId)
    {
        int removed;
        lock (_lock)
        {
            removed = _contributions.RemoveAll(c => c.PluginId == pluginId);
        }

        if (removed > 0)
        {
            _logger.Debug("已注销插件 {PluginId} 的 {Count} 个扩展卡片", pluginId, removed);
        }
    }

    public IReadOnlyList<ZoneContribution> GetContributions()
    {
        lock (_lock)
        {
            return _contributions.ToList();
        }
    }
}
