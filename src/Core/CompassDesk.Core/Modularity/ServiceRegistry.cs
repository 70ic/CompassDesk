using System.Collections.Concurrent;
using CompassDesk.Contracts.Abstractions;
using Serilog;

namespace CompassDesk.Core.Modularity;

/// <summary>
/// 轻量级线程安全单例服务注册表，供各模块与插件进行解耦的服务发现。
/// </summary>
public sealed class ServiceRegistry : IServiceRegistry
{
    private readonly ConcurrentDictionary<Type, object> _services = new();
    private readonly ILogger _logger;

    public ServiceRegistry(ILogger logger)
    {
        _logger = logger;
    }

    public void RegisterSingleton<TService>(TService instance) where TService : class
    {
        ArgumentNullException.ThrowIfNull(instance);
        _services[typeof(TService)] = instance;
        _logger.Debug("服务已注册: {ServiceType} -> {ImplType}", typeof(TService).Name, instance.GetType().Name);
    }

    public void Unregister<TService>() where TService : class
    {
        if (_services.TryRemove(typeof(TService), out _))
        {
            _logger.Debug("服务已注销: {ServiceType}", typeof(TService).Name);
        }
    }

    public T? GetService<T>() where T : class
    {
        return _services.TryGetValue(typeof(T), out var obj) ? obj as T : null;
    }

    public bool TryGetService<T>(out T? service) where T : class
    {
        if (_services.TryGetValue(typeof(T), out var obj) && obj is T typed)
        {
            service = typed;
            return true;
        }

        service = null;
        return false;
    }

    public T GetRequiredService<T>() where T : class
    {
        if (TryGetService<T>(out var service) && service is not null)
        {
            return service;
        }

        throw new InvalidOperationException($"未找到必需服务 {typeof(T).FullName}，请检查对应模块是否已启动。");
    }

    public IReadOnlyList<string> GetRegisteredServiceNames() =>
        _services.Keys.Select(t => t.Name).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
}
