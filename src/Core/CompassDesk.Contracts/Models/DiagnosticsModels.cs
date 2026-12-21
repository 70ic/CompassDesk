namespace CompassDesk.Contracts.Models;

public sealed class LogEntry
{
    public DateTimeOffset Timestamp { get; init; }
    public string Level { get; init; } = "Information";
    public string Zone { get; init; } = "Host";
    public string? PluginId { get; init; }
    public int ThreadId { get; init; }
    public string Message { get; init; } = string.Empty;
    public string? Exception { get; init; }
}
