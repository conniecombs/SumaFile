using System.Runtime.CompilerServices;

namespace SimpleFile.Core;

/// <summary>
/// Files and folders a queued transfer may read or change. This is a lexical scheduling
/// check only. The service still checks actual file identities and aliases at execution.
/// </summary>
internal sealed class TransferPathScope
{
    private static readonly StringComparer Order = StringComparer.OrdinalIgnoreCase;
    private readonly string _destination;
    private readonly string[] _sources;
    private readonly int _count;
    private readonly bool _move;
    private ConditionalWeakTable<TransferPathScope, Intersection>? _checkedMoves;
    private sealed record Intersection(bool Hit);

    internal TransferPathScope(string[] sources, string destination, bool move)
    {
        _destination = Key(destination);
        _move = move;
        _sources = new string[sources.Length];
        int used = 0;
        foreach (string path in sources)
        {
            if (!string.IsNullOrWhiteSpace(path)) _sources[used++] = Key(path);
        }

        // All descendants are contiguous after their parent because keys end in '\'.
        // Keep just the parent. Then only two neighbours of a search can overlap it.
        Array.Sort(_sources, 0, used, Order);
        int kept = 0;
        for (int i = 0; i < used; i++)
        {
            if (kept == 0 || !Under(_sources[i], _sources[kept - 1]))
                _sources[kept++] = _sources[i];
        }
        Array.Clear(_sources, kept, used - kept);
        _count = kept;
    }

    internal bool Overlaps(TransferPathScope other)
    {
        // Every generated output name is inside its destination folder.
        if (Under(_destination, other._destination) || Under(other._destination, _destination)
            || Touches(other._destination) || other.Touches(_destination))
            return true;

        // Readers can share their inputs. A move can retire an entire input tree.
        if (!_move && !other._move) return false;
        if (Math.Max(_count, other._count) <= 512) return SourcesIntersect(other);

        // Queue refreshes can run several times per state change. Remember a large
        // merge once per pair, without keeping finished jobs or their indexes alive.
        var cache = _checkedMoves ??= new();
        if (cache.TryGetValue(other, out var known)) return known.Hit;
        var result = new Intersection(SourcesIntersect(other));
        cache.TryAdd(other, result);
        return result.Hit;
    }

    private bool SourcesIntersect(TransferPathScope other)
    {
        var left = 0;
        var right = 0;
        while (left < _count && right < other._count)
        {
            var a = _sources[left];
            var b = other._sources[right];
            int order = Order.Compare(a, b);
            if (order == 0 || (order < 0 ? Under(b, a) : Under(a, b))) return true;
            if (order < 0) left++;
            else right++;
        }
        return false;
    }

    private bool Touches(string root)
    {
        int index = Array.BinarySearch(_sources, 0, _count, root, Order);
        if (index >= 0) return true;
        int next = ~index;
        return (next > 0 && Under(root, _sources[next - 1]))
            || (next < _count && Under(_sources[next], root));
    }

    private static bool Under(string path, string prefix) =>
        path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    private static string Key(string value)
    {
        var path = value.Replace('/', '\\').TrimEnd('\\');
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) && path.Length >= 6 && path[5] == ':')
            path = path[4..];

        // Resolve dot segments without touching the disk or interpreting relative
        // names against the process working directory. Keep UNC server/share roots.
        if (path.Contains(@"\.", StringComparison.Ordinal)
            || path.AsSpan(Math.Min(1, path.Length)).Contains(@"\\".AsSpan(), StringComparison.Ordinal))
        {
            bool unc = path.StartsWith(@"\\", StringComparison.Ordinal);
            bool rooted = path.StartsWith('\\');
            int floor = unc ? 2 : path.Length >= 2 && path[1] == ':' ? 1 : 0;
            var parts = new List<string>();
            foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".") continue;
                if (part == "..")
                {
                    if (parts.Count > floor && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
                    else if (!rooted && floor == 0) parts.Add(part);
                    continue;
                }
                parts.Add(part);
            }
            path = (unc ? @"\\" : rooted ? @"\" : "") + string.Join('\\', parts);
        }
        return path + '\\';
    }
}
