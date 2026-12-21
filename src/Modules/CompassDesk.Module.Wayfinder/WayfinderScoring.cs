using CompassDesk.Contracts.Models;

namespace CompassDesk.Module.Wayfinder;

/// <summary>
/// 指路评分与路径面包屑生成工具。
/// </summary>
public static class WayfinderScoring
{
    public static int Score(WayfinderEntry entry, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return entry.Kind switch
            {
                WayfinderEntryKind.Waypoint => 150,
                WayfinderEntryKind.PluginRoute => 120,
                WayfinderEntryKind.Reminder => 110,
                WayfinderEntryKind.Command => 100,
                WayfinderEntryKind.Application => 90,
                WayfinderEntryKind.Folder => 80,
                _ => 60
            };
        }

        var trimmed = query.Trim();
        var tokens = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var title = entry.Title ?? string.Empty;
        var path = entry.TargetPath ?? string.Empty;
        var note = entry.GuideNote ?? string.Empty;
        var category = entry.Category ?? string.Empty;
        var keywords = entry.Keywords ?? new List<string>();

        int score = 0;

        if (string.Equals(title, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            score += 1000;
        }
        else if (title.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase))
        {
            score += 700;
        }
        else if (title.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
        {
            score += 450;
        }

        if (keywords.Any(k => string.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            score += 400;
        }
        else if (keywords.Any(k => k.Contains(trimmed, StringComparison.OrdinalIgnoreCase)))
        {
            score += 280;
        }

        if (path.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
            note.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
            category.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
        {
            score += 180;
        }

        if (tokens.Length > 1)
        {
            var searchable = string.Join(' ', title, category, path, note, string.Join(' ', keywords));
            if (tokens.All(t => searchable.Contains(t, StringComparison.OrdinalIgnoreCase)))
            {
                score += 350;
            }
        }

        if (score > 0 && entry.Kind == WayfinderEntryKind.Waypoint)
        {
            score += 40;
        }

        return score;
    }

    public static string BuildBreadcrumb(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return string.Empty;
        }

        if (targetPath.Contains("://", StringComparison.Ordinal))
        {
            return targetPath.Replace("://", " › ").Replace('/', '›');
        }

        var parts = targetPath
            .Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length <= 6)
        {
            return string.Join(" › ", parts);
        }

        return $"{parts[0]} › {parts[1]} › … › {parts[^2]} › {parts[^1]}";
    }
}
