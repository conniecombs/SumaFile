using System.Buffers;
using System.IO.Enumeration;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

public enum ResultKind { All, Files, Folders }
public enum ResultSource { Search, FlatView, Collection }

/// <summary>A local view of already enumerated paths. It never changes a folder's own sort or filter.</summary>
public sealed record ResultProjection(ResultKind Kind = ResultKind.All, string Filter = "", string Sort = "", bool Ascending = true)
{
    public static FileEntry Entry(SearchResult result) => new()
    {
        Name = result.Name, Path = result.Path, IsDir = result.IsDir, Size = result.Size,
        Modified = result.Modified, Extension = result.Extension, IsSymlink = result.MatchType == "name-link",
    };

    public static bool Sortable(string column) =>
        column is "name" or "extension" or "type" or "path" or "parent" or "size" or "date" or "modified" or "rating" or "note" or "labels";

    public ResultProjection OrderBy(string column) =>
        this with { Sort = column, Ascending = column != Sort || !Ascending };

    // Only empty projections need a diagnostic. A slash selects path matching,
    // where colons (for example a drive letter) are literal characters.
    internal string? FilterError => string.IsNullOrWhiteSpace(Filter) || Filter.AsSpan().IndexOfAny('/', '\\') >= 0
        ? null : new FolderFilter(Filter).Error;

    private readonly record struct Keyed(SearchResult Row, string Text, long Modified, int Ordinal);

    internal SearchResult[] Apply(SearchResult[] rows, bool foldersFirst, bool naturalSort, CancellationToken ct,
        AnnotationIndex? annotations = null, IReadOnlyDictionary<string, Tag[]>? labels = null)
    {
        ct.ThrowIfCancellationRequested();
        var filter = Filter.Trim();
        if (rows.Length == 0 || filter.Length == 0 && Kind == ResultKind.All && Sort.Length == 0) return rows;
        var path = filter.AsSpan().IndexOfAny('/', '\\') >= 0 ? new PathFilter(filter) : null;
        var byName = path is null && filter.Length > 0 ? new FolderFilter(filter) : null;
        if (byName?.Error is not null) return [];

        // Filter into indices, not objects containing sort keys. The source array
        // belongs to the completed search and must survive later changes of view.
        var indices = ArrayPool<int>.Shared.Rent(rows.Length);
        try
        {
            var count = 0;
            for (var index = 0; index < rows.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                var row = rows[index];
                if (Kind == ResultKind.Files && row.IsDir || Kind == ResultKind.Folders && !row.IsDir) continue;
                if (byName != null && !byName.Matches(row.Name, row.IsDir, row.Size)) continue;
                if (path is not null && !path.Matches(row.Path)) continue;
                indices[count++] = index;
            }
            if (count == 0) return [];
            if (Sort.Length > 0 && count > 1)
                return Sorted(rows, indices.AsSpan(0, count), foldersFirst, naturalSort, ct, annotations, labels);
            if (count == rows.Length) return rows;
            var result = new SearchResult[count];
            for (var i = 0; i < count; i++) result[i] = rows[indices[i]];
            return result;
        }
        finally { ArrayPool<int>.Shared.Return(indices); }
    }

    // Prepare the path mask once per edit. FileSystemName treats a backslash
    // as an escape, so the general matcher needs forward slashes.
    private sealed class PathFilter(string filter)
    {
        private readonly string _native = filter.Replace('/', '\\');
        private readonly string _forward = filter.Replace('\\', '/');
        private readonly bool _glob = filter.AsSpan().IndexOfAny('*', '?') >= 0;
        private readonly string[]? _parts = filter.Contains('*') && !filter.Contains('?') && System.Text.Ascii.IsValid(filter)
            ? filter.Replace('\\', '/').Split('*') : null;

        internal bool Matches(string path)
        {
            if (!_glob && !path.Contains('/')) return path.Contains(_native, StringComparison.OrdinalIgnoreCase);
            if (!path.Contains('\\')) return MatchesNormalized(path);

            // Keep the temporary copy off the managed heap for ordinary paths.
            char[]? rented = null;
            Span<char> buffer = path.Length <= 512 ? stackalloc char[path.Length]
                : (rented = ArrayPool<char>.Shared.Rent(path.Length)).AsSpan(0, path.Length);
            try
            {
                path.AsSpan().Replace(buffer, '\\', '/');
                return MatchesNormalized(buffer);
            }
            finally
            {
                if (rented is not null) ArrayPool<char>.Shared.Return(rented, clearArray: true);
            }
        }

        private bool MatchesNormalized(ReadOnlySpan<char> text)
        {
            const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
            if (!_glob) return text.Contains(_forward, comparison);
            if (_parts is null || !System.Text.Ascii.IsValid(text))
                return FileSystemName.MatchesSimpleExpression(_forward, text, ignoreCase: true);

            // Between stars only the order of the literals matters. Match the
            // fixed ends first so a late substring cannot consume the suffix.
            if (!text.StartsWith(_parts[0], comparison)) return false;
            text = text[_parts[0].Length..];
            if (!text.EndsWith(_parts[^1], comparison)) return false;
            text = text[..^_parts[^1].Length];
            for (var i = 1; i < _parts.Length - 1; i++)
            {
                var found = text.IndexOf(_parts[i], comparison);
                if (found < 0) return false;
                text = text[(found + _parts[i].Length)..];
            }
            return true;
        }
    }

    private SearchResult[] Sorted(SearchResult[] rows, ReadOnlySpan<int> indices, bool foldersFirst, bool naturalSort,
        CancellationToken ct, AnnotationIndex? annotations, IReadOnlyDictionary<string, Tag[]>? labels)
    {
        var matches = new Keyed[indices.Length];
        for (var i = 0; i < indices.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var index = indices[i];
            var row = rows[index];
            var key = Sort switch
            {
                "labels" => EntryPresentation.LabelsText(labels?.GetValueOrDefault(row.Path)),
                "rating" => AnnotationIndex.Stars(annotations?.Find(row.Path)?.Rating ?? 0),
                "note" => annotations?.Find(row.Path)?.Note ?? "",
                "parent" => PathRules.GetParentPath(row.Path) ?? "",
                "path" => row.Path,
                "extension" => row.Extension,
                "type" => row.IsDir ? "folder" : row.Extension,
                _ => row.Name,
            };
            var modified = Sort is "date" or "modified" ? EntryPresentation.ParseModifiedMillis(row.Modified) : 0;
            matches[i] = new(row, key, modified, index);
        }

        var textOrder = EntryPresentation.TextOrder(naturalSort);
        var direction = Ascending ? 1 : -1;
        try
        {
            Array.Sort(matches, (left, right) =>
            {
                ct.ThrowIfCancellationRequested();
                if (foldersFirst && left.Row.IsDir != right.Row.IsDir) return left.Row.IsDir ? -1 : 1;
                int result = Sort switch
                {
                    "size" => left.Row.Size.CompareTo(right.Row.Size),
                    "date" or "modified" => left.Modified.CompareTo(right.Modified),
                    _ => textOrder(left.Text, right.Text),
                };
                if (result != 0) return direction * result;
                result = textOrder(left.Row.Name, right.Row.Name);
                if (result == 0) result = StringComparer.Ordinal.Compare(left.Row.Path, right.Row.Path);
                return result != 0 ? result : left.Ordinal.CompareTo(right.Ordinal);
            });
        }
        catch (InvalidOperationException) when (ct.IsCancellationRequested)
        {
            // Array.Sort wraps exceptions raised by its comparer.
            throw new OperationCanceledException(ct);
        }
        ct.ThrowIfCancellationRequested();
        return Array.ConvertAll(matches, static match => match.Row);
    }
}
