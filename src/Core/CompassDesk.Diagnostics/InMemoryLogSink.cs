using CompassDesk.Contracts.Models;
using Serilog.Core;
using Serilog.Events;

namespace CompassDesk.Diagnostics;

/// <summary>
/// 线程安全的 Serilog 内存环形缓冲 Sink，用于应用内实时排查面板。
/// </summary>
public sealed class InMemoryLogSink : ILogEventSink
{
    private readonly int _capacity;
    private readonly object _lock = new();
    private readonly LinkedList<LogEntry> _entries = new();

    public event Action<LogEntry>? LogReceived;

    public InMemoryLogSink(int capacity = 2000)
    {
        _capacity = Math.Max(100, capacity);
    }

    public void Emit(LogEvent logEvent)
    {
        var zone = ExtractStringProperty(logEvent, "Zone")
                   ?? ExtractStringProperty(logEvent, "SourceContext")
                   ?? "Host";
        var pluginId = ExtractStringProperty(logEvent, "PluginId");
        var threadId = ExtractIntProperty(logEvent, "ThreadId") ?? Environment.CurrentManagedThreadId;

        var entry = new LogEntry
        {
            Timestamp = logEvent.Timestamp,
            Level = logEvent.Level.ToString(),
            Zone = zone,
            PluginId = pluginId,
            ThreadId = threadId,
            Message = logEvent.RenderMessage(),
            Exception = logEvent.Exception?.ToString()
        };

        lock (_lock)
        {
            _entries.AddLast(entry);
            while (_entries.Count > _capacity)
            {
                _entries.RemoveFirst();
            }
        }

        try
        {
            LogReceived?.Invoke(entry);
        }
        catch
        {
            // 避免 UI 订阅异常中断日志写入链路
        }
    }

    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_lock)
        {
            return _entries.ToList();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
        }
    }

    private static string? ExtractStringProperty(LogEvent logEvent, string name)
    {
        if (!logEvent.Properties.TryGetValue(name, out var value))
        {
            return null;
        }

        if (value is ScalarValue scalar && scalar.Value is string s)
        {
            return s;
        }

        return value.ToString().Trim('"');
    }

    private static int? ExtractIntProperty(LogEvent logEvent, string name)
    {
        if (!logEvent.Properties.TryGetValue(name, out var value))
        {
            return null;
        }

        if (value is ScalarValue scalar && scalar.Value is int i)
        {
            return i;
        }

        return int.TryParse(value.ToString(), out var parsed) ? parsed : null;
    }
}
