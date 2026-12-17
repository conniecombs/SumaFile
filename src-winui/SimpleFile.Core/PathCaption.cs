using System.Globalization;

namespace SimpleFile.Core;

/// <summary>Display-only path shortening. Callers keep the complete path for navigation, editing and accessibility.</summary>
internal static class PathCaption
{
    internal static string Fit(string text, double width, Func<string, double> measure)
    {
        if (width <= 0 || !Path.IsPathFullyQualified(text) || measure(text) <= width) return text;
        foreach (var separator in new[] { "  ↔  ", "  →  ", "  ←  ", " ↔ ", " -> " })
        {
            var split = text.IndexOf(separator, StringComparison.Ordinal);
            if (split <= 0 || !Path.IsPathFullyQualified(text[(split + separator.Length)..])) continue;
            var left = text[..split];
            var right = text[(split + separator.Length)..];
            var space = Math.Max(0, width - measure(separator));
            var forLeft = Math.Max(space / 2, space - measure(right));
            var pair = Pair(left, right, forLeft, space - forLeft, measure);
            return pair.Left + separator + pair.Right;
        }
        return Single(text, width, measure);
    }

    internal static (string Left, string Right) Pair(string left, string right, double leftWidth, double rightWidth,
        Func<string, double> measure)
    {
        var first = Single(left, leftWidth, measure);
        var second = Single(right, rightWidth, measure);
        if (!string.Equals(first, second, StringComparison.OrdinalIgnoreCase)
            || string.Equals(left, right, StringComparison.OrdinalIgnoreCase)) return (first, second);

        // Two destinations with the same leaf can look identical after shortening.
        // Surface the closest differing folder, even if we have to elide the common tail.
        var a = left.TrimEnd('\\', '/').Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var b = right.TrimEnd('\\', '/').Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        var common = 0;
        while (common < Math.Min(a.Length, b.Length) &&
            string.Equals(a[^(common + 1)], b[^(common + 1)], StringComparison.OrdinalIgnoreCase)) common++;
        if (common == 0 || common >= Math.Min(a.Length, b.Length)) return (first, second);
        return (Distinct(left, leftWidth), Distinct(right, rightWidth));

        string Distinct(string path, double width)
        {
            var prefix = Path.GetPathRoot(path) ?? "";
            var through = path.TrimEnd('\\', '/').AsSpan();
            for (var i = 0; i < common; i++)
            {
                var at = through.LastIndexOfAny('\\', '/');
                if (at <= prefix.Length) return Single(path, width, measure);
                through = through[..at].TrimEnd("\\/");
            }
            const string tail = @"\…";
            var remaining = width - measure(tail);
            return remaining <= measure("…") ? Single(path, width, measure)
                : Single(through.ToString(), remaining, measure) + tail;
        }
    }

    private static string Single(string path, double width, Func<string, double> measure)
    {
        if (measure(path) <= width) return path;
        var root = Path.GetPathRoot(path) ?? "";
        if (root.Length == 0) return path;
        if (!Path.EndsInDirectorySeparator(root)) root += "\\";
        var rest = path[Math.Min(path.Length, root.Length)..].TrimEnd('\\', '/');
        if (rest.Length == 0) return Clip(root, width, measure);
        // Add complete segments from the end. Bound work on very deep paths.
        var prefix = root + "…\\";
        var at = rest.LastIndexOfAny(['\\', '/']);
        var leaf = rest[(at + 1)..];
        if (at < 0) prefix = root;
        if (measure(prefix + leaf) > width)
        {
            if (measure(prefix + "…") >= width) return Clip(root + leaf, width, measure);
            return prefix + Clip(leaf, width - measure(prefix), measure);
        }
        var result = prefix + leaf;
        for (var i = 0; i < 24 && at > 0; i++)
        {
            at = rest.LastIndexOfAny(['\\', '/'], at - 1);
            if (at < 0) break;
            var candidate = prefix + rest[(at + 1)..];
            if (measure(candidate) > width) break;
            result = candidate;
        }
        return result;
    }

    private static string Clip(string text, double width, Func<string, double> measure)
    {
        if (measure(text) <= width) return text;
        var starts = StringInfo.ParseCombiningCharacters(text);
        var low = 0;
        var high = starts.Length - 1;
        var best = "…";
        while (low <= high)
        {
            var count = low + (high - low) / 2;
            var left = (count + 1) / 2;
            var right = count / 2;
            var candidate = text[..starts[left]] + "…" + (right == 0 ? "" : text[starts[^right]..]);
            if (measure(candidate) <= width)
            {
                best = candidate;
                low = count + 1;
            }
            else high = count - 1;
        }
        return best;
    }
}
