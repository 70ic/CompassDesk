using CompassDesk.Contracts.Models;

namespace CompassDesk.Module.Wayfinder;

/// <summary>
/// 指路评分与路径面包屑生成工具。
/// </summary>
public static class WayfinderScoring
{
    public static int Score(WayfinderEntry entry, string? query) => Score(entry, new SearchQuery(query));

    internal readonly struct SearchQuery
    {
        public string Text { get; }
        public string[] Tokens { get; }

        public SearchQuery(string? query)
        {
            Text = query?.Trim() ?? string.Empty;
            var hasWhitespace = false;
            foreach (var ch in Text)
            {
                if (char.IsWhiteSpace(ch))
                {
                    hasWhitespace = true;
                    break;
                }
            }
            Tokens = hasWhitespace
                ? Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                : Array.Empty<string>();
        }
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

        ReadOnlySpan<char> span = targetPath.AsSpan();
        const string Separator = " › ";
        int count = 0;
        Range r0 = default, r1 = default, rPrev = default, rLast = default;
        int start = 0;

        while (start < span.Length)
        {
            int rel = span[start..].IndexOfAny('\\', '/');
            int end = rel < 0 ? span.Length : start + rel;
            int segStart = start;
            int segEnd = end;
            while (segStart < segEnd && char.IsWhiteSpace(span[segStart])) segStart++;
            while (segEnd > segStart && char.IsWhiteSpace(span[segEnd - 1])) segEnd--;

            if (segEnd > segStart)
            {
                var r = segStart..segEnd;
                if (count == 0) r0 = r;
                else if (count == 1) r1 = r;
                rPrev = rLast;
                rLast = r;
                count++;
            }

            start = rel < 0 ? span.Length : end + 1;
        }

        if (count == 0)
        {
            return string.Empty;
        }

        if (count > 6)
        {
            const string Ellipsis = " › … › ";
            var s0 = span[r0];
            var s1 = span[r1];
            var sp = span[rPrev];
            var sl = span[rLast];
            int total = s0.Length + s1.Length + sp.Length + sl.Length + Separator.Length * 2 + Ellipsis.Length;
            return string.Create(total, (targetPath, r0, r1, rPrev, rLast), static (dst, st) =>
            {
                var src = st.targetPath.AsSpan();
                int pos = 0;
                var seg = src[st.r0]; seg.CopyTo(dst[pos..]); pos += seg.Length;
                Separator.AsSpan().CopyTo(dst[pos..]); pos += Separator.Length;
                seg = src[st.r1]; seg.CopyTo(dst[pos..]); pos += seg.Length;
                Ellipsis.AsSpan().CopyTo(dst[pos..]); pos += Ellipsis.Length;
                seg = src[st.rPrev]; seg.CopyTo(dst[pos..]); pos += seg.Length;
                Separator.AsSpan().CopyTo(dst[pos..]); pos += Separator.Length;
                src[st.rLast].CopyTo(dst[pos..]);
            });
        }

        Span<Range> ranges = stackalloc Range[6];
        int written = 0;
        start = 0;
        while (start < span.Length && written < count)
        {
            int rel = span[start..].IndexOfAny('\\', '/');
            int end = rel < 0 ? span.Length : start + rel;
            int segStart = start;
            int segEnd = end;
            while (segStart < segEnd && char.IsWhiteSpace(span[segStart])) segStart++;
            while (segEnd > segStart && char.IsWhiteSpace(span[segEnd - 1])) segEnd--;

            if (segEnd > segStart)
            {
                ranges[written++] = segStart..segEnd;
            }

            start = rel < 0 ? span.Length : end + 1;
        }

        if (written == 1)
        {
            return span[ranges[0]].ToString();
        }

        int totalLen = Separator.Length * (written - 1);
        for (int i = 0; i < written; i++)
        {
            totalLen += span[ranges[i]].Length;
        }

        return string.Create(totalLen, (targetPath, written, r0: ranges[0], r1: ranges[1], r2: ranges[2], r3: ranges[3], r4: ranges[4], r5: ranges[5]), static (dst, st) =>
        {
            var src = st.targetPath.AsSpan();
            int pos = 0;
            for (int i = 0; i < st.written; i++)
            {
                if (i > 0)
                {
                    Separator.AsSpan().CopyTo(dst[pos..]);
                    pos += Separator.Length;
                }
                var r = i switch
                {
                    0 => st.r0,
                    1 => st.r1,
                    2 => st.r2,
                    3 => st.r3,
                    4 => st.r4,
                    _ => st.r5
                };
                var seg = src[r];
                seg.CopyTo(dst[pos..]);
                pos += seg.Length;
            }
        });
    }
}
