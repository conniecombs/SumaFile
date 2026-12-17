namespace SimpleFile.Core;

/// <summary>
/// Decode a whole selection before asking the filesystem about any of it.
/// A virtual item or a line of prose must never silently disappear from a move.
/// </summary>
internal static class ClipboardFiles
{
    internal const int MaximumCharacters = 28 * 1024 * 1024;

    internal static string[] ParseText(string? text, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        if (text.Length > MaximumCharacters) throw new InvalidDataException("The list of paths is too long.");
        using var reader = new StringReader(text);
        return Parse(Lines(), token);

        IEnumerable<string> Lines()
        {
            while (reader.ReadLine() is { } raw)
            {
                token.ThrowIfCancellationRequested();
                var line = raw.Trim();
                if (line.Length == 0) continue;
                yield return line.Length >= 2 && line[0] == '"' && line[^1] == '"' ? line[1..^1] : line;
            }
        }
    }

    internal static string[] Parse(IEnumerable<string> paths, CancellationToken token = default)
    {
        var ordered = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long length = 0;
        int count = 0;
        foreach (var raw in paths)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(raw))
                throw new InvalidDataException("One of the items has no file path. Save it to a folder first.");
            length += raw.Length;
            if (++count > FileCollection.MaximumItems || length > MaximumCharacters)
                throw new InvalidDataException("The selection is too large. Try fewer files at once.");
            var path = FileCollection.OrdinaryPath(raw);
            if (seen.Add(path)) ordered.Add(path);
        }
        return [.. ordered];
    }

    internal static async Task<string[]> VerifyAsync(string[] paths, CancellationToken token,
        Func<string, PathExistence>? probe = null)
    {
        token.ThrowIfCancellationRequested();
        probe ??= NativePath.Existence;
        // A slow share should consume its own slots even if the first file was local.
        // The enclosing request owns one deadline for all drives and shares together.
        foreach (var group in paths.GroupBy(path => Path.GetPathRoot(path), StringComparer.OrdinalIgnoreCase))
        {
            await PathProbe.Shared.RunAsync(group.First(), ct =>
            {
                foreach (var path in group)
                {
                    ct.ThrowIfCancellationRequested();
                    switch (probe(path))
                    {
                        case PathExistence.Missing: throw new FileNotFoundException($"A source is missing. {path}", path);
                        case PathExistence.Unknown: throw new IOException($"Cannot check this source. {path}");
                    }
                }
                return Task.FromResult(true);
            }, TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
        }
        return paths;
    }
}
