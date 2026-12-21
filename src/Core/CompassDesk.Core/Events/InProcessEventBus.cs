using CompassDesk.Contracts.Abstractions;
using CompassDesk.Contracts.Events;
using Serilog;

namespace CompassDesk.Core.Events;

/// <summary>
/// 进程内解耦事件总线，用于各分区和插件之间的异步通信与异常隔离。
/// </summary>
public sealed class InProcessEventBus : IEventBus
{
    private readonly ILogger _logger;
    private readonly object _lock = new();
    private readonly Dictionary<Type, List<Delegate>> _handlers = new();

    public InProcessEventBus(ILogger logger)
    {
        _logger = logger;
    }

    public IDisposable Subscribe<TEvent>(Action<TEvent> handler) where TEvent : IAppEvent
    {
        ArgumentNullException.ThrowIfNull(handler);

        lock (_lock)
        {
            if (!_handlers.TryGetValue(typeof(TEvent), out var list))
            {
                list = new List<Delegate>();
                _handlers[typeof(TEvent)] = list;
            }
            list.Add(handler);
        }

        return new Subscription(() =>
        {
            lock (_lock)
            {
                if (_handlers.TryGetValue(typeof(TEvent), out var list))
                {
                    list.Remove(handler);
                }
            }
        });
    }

    public void Publish<TEvent>(TEvent evt) where TEvent : IAppEvent
    {
        List<Delegate> snapshot;
        lock (_lock)
        {
            if (!_handlers.TryGetValue(typeof(TEvent), out var list) || list.Count == 0)
            {
                return;
            }
            snapshot = list.ToList();
        }

        foreach (var del in snapshot)
        {
            if (del is not Action<TEvent> action)
            {
                continue;
            }

            try
            {
                action(evt);
            }
            catch (Exception ex)
            {
                _logger.Error(ex, "事件总线处理 {EventType} 时发生未捕获异常（已隔离，不影响主流程）", typeof(TEvent).Name);
            }
        }
    }

    private sealed class Subscription : IDisposable
    {
        private Action? _unsubscribe;

        public Subscription(Action unsubscribe) => _unsubscribe = unsubscribe;

        public void Dispose()
        {
            var action = Interlocked.Exchange(ref _unsubscribe, null);
            action?.Invoke();
        }
    }
}
