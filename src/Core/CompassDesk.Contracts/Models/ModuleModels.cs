namespace CompassDesk.Contracts.Models;

public enum ModuleCategory
{
    Core,
    Productivity,
    Navigation,
    Plugin,
    System
}

public enum ModuleLifecycleState
{
    Registered,
    Configured,
    Initialized,
    Running,
    Stopped,
    Disabled,
    Faulted
}

public enum HealthStatus
{
    Healthy,
    Degraded,
    Unhealthy
}

public sealed class ModuleHealthReport
{
    public string ModuleId { get; init; } = string.Empty;
    public HealthStatus Status { get; init; } = HealthStatus.Healthy;
    public string Summary { get; init; } = string.Empty;
    public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.Now;
    public Dictionary<string, string> Details { get; init; } = new();
}

public sealed class ModuleDescriptor
{
    public string ModuleId { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public string Version { get; init; } = AppMetadata.DisplayVersion;
    public ModuleCategory Category { get; init; } = ModuleCategory.Productivity;
    public string Description { get; init; } = string.Empty;
    public string IconGlyph { get; init; } = "📦";
    public int DefaultOrder { get; init; }
    public bool IsCoreModule { get; init; }
    public IReadOnlyList<string> Dependencies { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> OptionalDependencies { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ProvidedCapabilities { get; init; } = Array.Empty<string>();
}

public sealed class ModuleRuntimeInfo
{
    public required ModuleDescriptor Descriptor { get; init; }
    public ModuleLifecycleState State { get; init; } = ModuleLifecycleState.Registered;
    public bool Enabled { get; init; } = true;
    public int Order { get; init; }
    public long StartupDurationMs { get; init; }
    public string? LastError { get; init; }
    public ModuleHealthReport? LastHealth { get; init; }
}

public sealed record ModuleOperationResult(
    bool Success,
    string Message,
    ModuleLifecycleState CurrentState);

public sealed class ModulePreference
{
    public string ModuleId { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public int Order { get; set; }

    public ModulePreference Clone() => new()
    {
        ModuleId = ModuleId,
        Enabled = Enabled,
        Order = Order
    };
}
