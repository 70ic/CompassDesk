using System.Text.Json.Serialization;

namespace CompassDesk.Contracts.Models;

public enum DesktopCardKind
{
    Note = 0,
    Provider = 1,
    Reminders = 2,
    Wayfinder = 3
}

public sealed class DesktopCardItem
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DesktopCardKind Kind { get; set; } = DesktopCardKind.Note;
    public string? ProviderId { get; set; }
    public bool IsCustomTitle { get; set; }
    public string Content { get; set; } = string.Empty;
    public bool IsVisible { get; set; }
    public bool IsTopmost { get; set; }
    public bool IsLocked { get; set; }
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Width { get; set; } = 300;
    public double Height { get; set; } = 240;
    public double GlassOpacity { get; set; } = 0.55;
    public int Order { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    [JsonIgnore]
    public bool IsProviderCard => Kind != DesktopCardKind.Note || !string.IsNullOrWhiteSpace(ProviderId);

    [JsonIgnore]
    public bool IsBuiltIn => IsProviderCard;

    public DesktopCardItem Clone() => new()
    {
        Id = Id,
        Title = Title,
        Kind = Kind,
        ProviderId = ProviderId,
        IsCustomTitle = IsCustomTitle,
        Content = Content,
        IsVisible = IsVisible,
        IsTopmost = IsTopmost,
        IsLocked = IsLocked,
        Left = Left,
        Top = Top,
        Width = Width,
        Height = Height,
        GlassOpacity = GlassOpacity,
        Order = Order,
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt
    };
}

public sealed class DesktopCardRowAction
{
    public required string Label { get; init; }
    public bool IsPrimary { get; init; }
    public Func<CancellationToken, Task>? ExecuteAsync { get; init; }
}

public sealed class DesktopCardRow
{
    public required string Title { get; init; }
    public string Subtitle { get; init; } = string.Empty;
    public IReadOnlyList<DesktopCardRowAction> Actions { get; init; } = Array.Empty<DesktopCardRowAction>();
}

public sealed class DesktopCardContentSnapshot
{
    public string Summary { get; init; } = string.Empty;
    public string EmptyText { get; init; } = string.Empty;
    public string? FooterLinkText { get; init; }
    public IReadOnlyList<DesktopCardRow> Rows { get; init; } = Array.Empty<DesktopCardRow>();
}

public sealed class DesktopCardProviderRegistration
{
    public required string CardId { get; init; }
    public required string OwnerId { get; init; }
    public required Func<string> GetTitle { get; init; }
    public string IconGlyph { get; init; } = "\uE80A";
    public string? TargetModuleId { get; init; }
    public double DefaultWidth { get; init; } = 300;
    public double DefaultHeight { get; init; } = 280;
    public int DisplayOrder { get; init; } = 100;
    public required Func<DesktopCardContentSnapshot> BuildSnapshot { get; init; }
}
