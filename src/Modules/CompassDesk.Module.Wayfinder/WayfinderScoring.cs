using CompassDesk.Contracts.Models;

namespace CompassDesk.Module.Wayfinder;

/// <summary>
/// 指路评分与路径面包屑生成工具。
/// </summary>
public static class WayfinderScoring
{
    public static int Score(WayfinderEntry entry, string? query) => Score(entry, new SearchQuery(query));

    internal readonly struct SearchQuery(string? query)
    {
        public string Text { get; } = query?.Trim() ?? string.Empty;
        public string[] Tokens { get; } = query?.Contains(' ') == true
            ? query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : Array.Empty<string>();
    }

    internal static int Score(WayfinderEntry entry, in SearchQuery query)
    {
        var trimmed = query.Text;
        if (trimmed.Length == 0)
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

        var title = entry.Title ?? string.Empty;
        var path = entry.TargetPath ?? string.Empty;
        var note = entry.GuideNote ?? string.Empty;
        var category = entry.Category ?? string.Empty;
        var keywords = entry.Keywords;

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

        if (keywords is not null)
        {
            var keywordScore = 0;
            foreach (var keyword in keywords)
            {
                if (string.Equals(keyword, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    keywordScore = 400;
                    break;
                }
                if (keywordScore == 0 && keyword?.Contains(trimmed, StringComparison.OrdinalIgnoreCase) == true)
                {
                    keywordScore = 280;
                }
            }
            score += keywordScore;
        }

        if (path.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
            note.Contains(trimmed, StringComparison.OrdinalIgnoreCase) ||
            category.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
        {
            score += 180;
        }

        if (query.Tokens.Length > 1)
        {
            // 词中没有空格，逐字段查找与拼接所有字段再查找等价。
            foreach (var token in query.Tokens)
            {
                if (!title.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                    !category.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                    !path.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                    !note.Contains(token, StringComparison.OrdinalIgnoreCase) &&
                    !ContainsKeyword(keywords, token))
                {
                    return WithWaypointBonus(entry, score);
                }
            }
            score += 350;
        }

        return WithWaypointBonus(entry, score);
    }

    private static int WithWaypointBonus(WayfinderEntry entry, int score) =>
        score > 0 && entry.Kind == WayfinderEntryKind.Waypoint ? score + 40 : score;

    private static bool ContainsKeyword(List<string>? keywords, string token)
    {
        if (keywords is null) return false;
        foreach (var keyword in keywords)
        {
            if (keyword?.Contains(token, StringComparison.OrdinalIgnoreCase) == true) return true;
        }
        return false;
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

        var parts = targetPath.Split(PathSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (parts.Length <= 6)
        {
            return string.Join(" › ", parts);
        }

        return $"{parts[0]} › {parts[1]} › … › {parts[^2]} › {parts[^1]}";
    }

    private static readonly char[] PathSeparators = { '\\', '/' };
}
