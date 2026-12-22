namespace CompassDesk.Contracts.Models;

public enum WayfinderEntryKind
{
    File,
    Folder,
    Application,
    Waypoint,
    Reminder,
    Command,
    PluginRoute
}

public sealed class WayfinderEntry
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Subtitle { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty;
    public WayfinderEntryKind Kind { get; set; } = WayfinderEntryKind.File;
    public string Category { get; set; } = "常规";
    public string BreadcrumbGuide { get; set; } = string.Empty;
    public string GuideNote { get; set; } = string.Empty;
    public List<string> Keywords { get; set; } = new();
    public string SourceId { get; set; } = string.Empty;
    public string SourceName { get; set; } = string.Empty;
    public int Score { get; set; }
    public string? CustomActionId { get; set; }
    public DateTimeOffset? LastModified { get; set; }

    public WayfinderEntry CloneWithScore(int score) => new()
    {
        Id = Id,
        Title = Title,
        Subtitle = Subtitle,
        TargetPath = TargetPath,
        Kind = Kind,
        Category = Category,
        BreadcrumbGuide = BreadcrumbGuide,
        GuideNote = GuideNote,
        Keywords = Keywords is null ? new() : new List<string>(Keywords),
        SourceId = SourceId,
        SourceName = SourceName,
        Score = score,
        CustomActionId = CustomActionId,
        LastModified = LastModified
    };
}

public sealed class WayfinderIndexRoot
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string DisplayName { get; set; } = string.Empty;
    public string RootPath { get; set; } = string.Empty;
    public int MaxDepth { get; set; } = 2;
    public List<string> IncludeExtensions { get; set; } = new();
    public List<string> ExcludeDirectories { get; set; } = new()
    {
        ".git", "node_modules", "bin", "obj", ".vs", "$RECYCLE.BIN", "System Volume Information"
    };
    public bool Enabled { get; set; } = true;

    public WayfinderIndexRoot Clone() => new()
    {
        Id = Id,
        DisplayName = DisplayName,
        RootPath = RootPath,
        MaxDepth = MaxDepth,
        IncludeExtensions = new List<string>(IncludeExtensions),
        ExcludeDirectories = new List<string>(ExcludeDirectories),
        Enabled = Enabled
    };
}

public sealed class CustomWaypoint
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = string.Empty;
    public string TargetPath { get; set; } = string.Empty;
    public string Category { get; set; } = "常用路标";
    public string GuideNote { get; set; } = string.Empty;
    public List<string> Keywords { get; set; } = new();
    public bool PinnedToOverview { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public CustomWaypoint Clone() => new()
    {
        Id = Id,
        Title = Title,
        TargetPath = TargetPath,
        Category = Category,
        GuideNote = GuideNote,
        Keywords = new List<string>(Keywords),
        PinnedToOverview = PinnedToOverview,
        CreatedAt = CreatedAt
    };
}

public sealed class WayfinderIndexStatus
{
    public bool IsIndexing { get; init; }
    public int TotalIndexedEntries { get; init; }
    public DateTimeOffset? LastIndexedAt { get; init; }
    public long LastDurationMs { get; init; }
    public string? LastError { get; init; }
}
