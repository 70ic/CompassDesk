using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using CompassDesk.Contracts.Models;
using Serilog;

namespace CompassDesk.Core.Modularity;

public sealed class DesktopCardRegistry : IDesktopCardRegistry
{
    private readonly object _lock = new();
    private readonly Dictionary<string, DesktopCardProviderRegistration> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly IEventBus _eventBus;
    private readonly ILogger _logger;

    public DesktopCardRegistry(IEventBus eventBus, ILogger logger)
    {
        _eventBus = eventBus;
        _logger = logger;
    }

    public void RegisterProvider(DesktopCardProviderRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (string.IsNullOrWhiteSpace(registration.CardId))
            throw new ArgumentException("CardId 不能为空。", nameof(registration));
        if (string.IsNullOrWhiteSpace(registration.OwnerId))
            throw new ArgumentException("OwnerId 不能为空。", nameof(registration));
        if (registration.GetTitle is null)
            throw new ArgumentException("GetTitle 不能为空。", nameof(registration));
        if (registration.BuildSnapshot is null)
            throw new ArgumentException("BuildSnapshot 不能为空。", nameof(registration));

        lock (_lock)
        {
            _providers[registration.CardId] = registration;
        }

        _logger.Information("已注册桌面卡片提供方: {CardId} (Owner={OwnerId})", registration.CardId, registration.OwnerId);
        _eventBus.Publish(new DesktopCardProvidersChangedEvent(registration.CardId));
    }

    public void UnregisterProvider(string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId)) return;

        bool removed;
        lock (_lock)
        {
            removed = _providers.Remove(cardId);
        }

        if (removed)
        {
            _logger.Information("已注销桌面卡片提供方: {CardId}", cardId);
            _eventBus.Publish(new DesktopCardProvidersChangedEvent(cardId));
        }
    }

    public void UnregisterByOwner(string ownerId)
    {
        if (string.IsNullOrWhiteSpace(ownerId)) return;

        int removed = 0;
        lock (_lock)
        {
            var keys = _providers
                .Where(kv => string.Equals(kv.Value.OwnerId, ownerId, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in keys)
            {
                if (_providers.Remove(key))
                {
                    removed++;
                }
            }
        }

        if (removed > 0)
        {
            _logger.Debug("已注销 {OwnerId} 的 {Count} 个桌面卡片提供方", ownerId, removed);
            _eventBus.Publish(new DesktopCardProvidersChangedEvent(null));
        }
    }

    public void NotifyProviderUpdated(string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId)) return;
        bool exists;
        lock (_lock)
        {
            exists = _providers.ContainsKey(cardId);
        }
        if (exists)
        {
            _eventBus.Publish(new DesktopCardProviderContentChangedEvent(cardId));
        }
    }

    public IReadOnlyList<DesktopCardProviderRegistration> GetProviders()
    {
        lock (_lock)
        {
            return _providers.Values
                .OrderBy(p => p.DisplayOrder)
                .ThenBy(p => p.CardId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public DesktopCardProviderRegistration? GetProvider(string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId)) return null;
        lock (_lock)
        {
            return _providers.TryGetValue(cardId, out var reg) ? reg : null;
        }
    }
}
