using CompassDesk.Contracts.Models;
using Serilog.Core;
using Serilog.Events;

namespace CompassDesk.Diagnostics;

/// <summary>
/// 线程安全的 Serilog 固定容量环形数组 Sink，用于应用内实时排查面板。
/// </summary>
public sealed class InMemoryLogSink : ILogEventSink
{
    private readonly int _capacity;
    private readonly object _lock = new();
    private readonly LogEntry[] _buffer;
    private int _head;
    private int _count;

    public event Action<LogEntry>? LogReceived;

    public InMemoryLogSink(int capacity = 2000)
    {
        _capacity = Math.Max(100, capacity);
        _buffer = new LogEntry[_capacity];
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
            var writeIndex = (_head + _count) % _capacity;
            _buffer[writeIndex] = entry;
            if (_count < _capacity)
            {
                _count++;
            }
            else
            {
                _head = (_head + 1) % _capacity;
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

    /// <summary>
    /// 按从旧到新顺序返回当前缓冲快照。
    /// </summary>
    public IReadOnlyList<LogEntry> Snapshot()
    {
        lock (_lock)
        {
            if (_count == 0)
            {
                return Array.Empty<LogEntry>();
            }

            var result = new LogEntry[_count];
            for (int i = 0; i < _count; i++)
            {
                result[i] = _buffer[(_head + i) % _capacity];
            }
            return result;
        }
    }

    /// <summary>
    /// 从最新日志开始倒序筛选，命中 maxCount 条后立即停止，避免全量拷贝与反转。
    /// </summary>
    public IReadOnlyList<LogEntry> QueryRecent(
        string? levelFilter = null,
        string? zoneFilter = null,
        string? searchKeyword = null,
        int maxCount = 500)
    {
        var limit = Math.Max(1, maxCount);
        var hasLevel = !string.IsNullOrWhiteSpace(levelFilter) &&
                       !string.Equals(levelFilter, "All", StringComparison.OrdinalIgnoreCase) &&
                       !string.Equals(levelFilter, "全部", StringComparison.OrdinalIgnoreCase);
        var hasZone = !string.IsNullOrWhiteSpace(zoneFilter) &&
                      !string.Equals(zoneFilter, "All", StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(zoneFilter, "全部", StringComparison.OrdinalIgnoreCase);
        var kw = string.IsNullOrWhiteSpace(searchKeyword) ? null : searchKeyword.Trim();

        lock (_lock)
        {
            if (_count == 0)
            {
                return Array.Empty<LogEntry>();
            }

            var results = new List<LogEntry>(Math.Min(_count, limit));
            for (int offset = _count - 1; offset >= 0 && results.Count < limit; offset--)
            {
                var entry = _buffer[(_head + offset) % _capacity];

                if (hasLevel && !string.Equals(entry.Level, levelFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (hasZone && !entry.Zone.Contains(zoneFilter!, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (kw is not null &&
                    !entry.Message.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                    !entry.Zone.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                    !(entry.Exception?.Contains(kw, StringComparison.OrdinalIgnoreCase) ?? false))
                {
                    continue;
                }

                results.Add(entry);
            }

            return results;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_buffer, 0, _buffer.Length);
            _head = 0;
            _count = 0;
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
