namespace SimpleFile.Core;

public sealed record ConflictFileSnapshot(string Path, string Kind, long? Size, DateTime? ModifiedUtc)
{
    /// <summary>
    /// Whether the conflict dialog shows a small picture of the item beside its details: a file of a picture type
    /// the app makes thumbnails of itself. Two versions of a photo are told apart at a glance, which their sizes
    /// and dates do not do.
    /// </summary>
    public bool HasThumbnail =>
        Kind == "File"
        && System.IO.Path.GetExtension(Path).TrimStart('.').ToLowerInvariant() is "jpg" or "jpeg" or "png" or "gif" or "webp" or "bmp";

    public bool KnownType => Kind is "File" or "Folder" or "Link";
    public string Description => Kind + (Size is { } size ? $" · {size:N0} bytes" : "")
        + (ModifiedUtc is { } modified ? $" · Modified {modified.ToLocalTime():g}" : "");
}

public sealed record TransferConflictComparison(
    ConflictFileSnapshot Incoming, ConflictFileSnapshot Existing, string Comparison, string KeepBothName)
{
    public bool KnownTypes => Incoming.KnownType && Existing.KnownType;
    public bool CanReplace => KnownTypes && Incoming.Kind != "Folder" && Existing.Kind != "Folder"
        && !PathRules.PathsEqual(Incoming.Path, Existing.Path);
}

public static class TransferConflictComparisonLoader
{
    public static IReadOnlyList<TransferConflictComparison> Load(
        IReadOnlyList<string> sources, string destination, IReadOnlyList<string> conflicts, CancellationToken token,
        string? existingConflictPath = null, string? incomingConflictPath = null)
    {
        var result = new List<TransferConflictComparison>();
        foreach (var (source, target) in Pairs(sources, destination, conflicts, token, existingConflictPath, incomingConflictPath))
        {
            var incoming = Read(source);
            token.ThrowIfCancellationRequested();
            var (existing, suggested) = ReadTarget(target, conflicts.Count == 1, token);
            result.Add(new(incoming, existing, Compare(incoming, existing), suggested));
        }
        return result;
    }

    // Resolve the selected name off the dispatcher. The two reads must use
    // their own drive limits, including when the source is a stalled share
    // and the destination is on the PC. One deadline covers the whole prompt.
    internal static async Task<IReadOnlyList<TransferConflictComparison>> LoadAsync(
        IReadOnlyList<string> sources, string destination, IReadOnlyList<string> conflicts, TimeSpan timeout, CancellationToken token,
        string? existingConflictPath = null, string? incomingConflictPath = null, PathProbe? probes = null)
    {
        probes ??= PathProbe.Shared;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var ct = deadline.Token;
        try
        {
            var pairs = await Task.Run(() => Pairs(sources, destination, conflicts, ct,
                existingConflictPath, incomingConflictPath).ToArray(), ct).ConfigureAwait(false);
            var result = new List<TransferConflictComparison>(pairs.Length);
            foreach (var (source, target) in pairs)
            {
                ct.ThrowIfCancellationRequested();
                var incoming = source is null ? Task.FromResult(Read(null))
                    : probes.ReadAsync(source, () => Read(source), timeout, ct);
                var targetRead = probes.ReadAsync(target, () => ReadTarget(target, conflicts.Count == 1, ct), timeout, ct);
                await Task.WhenAll(incoming, targetRead).ConfigureAwait(false);
                var item = await incoming.ConfigureAwait(false);
                var (existing, suggested) = await targetRead.ConfigureAwait(false);
                result.Add(new(item, existing, Compare(item, existing), suggested));
            }
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("The drive took too long to compare these items.");
        }
    }

    private static IEnumerable<(string? Source, string Target)> Pairs(
        IReadOnlyList<string> sources, string destination, IReadOnlyList<string> conflicts, CancellationToken token,
        string? existingConflictPath, string? incomingConflictPath)
    {
        var root = Path.GetFullPath(destination);
        foreach (var name in conflicts.Take(6))
        {
            token.ThrowIfCancellationRequested();
            var target = Path.GetFullPath(existingConflictPath is not null && Path.IsPathFullyQualified(existingConflictPath)
                && PathRules.PathContains(destination, existingConflictPath)
                ? existingConflictPath : Path.Combine(root, name));
            if (!PathRules.PathContains(root, target))
                throw new InvalidDataException("The conflict is outside the selected destination.");
            var relative = Path.GetRelativePath(root, target);
            var source = incomingConflictPath;
            if (source is null)
            {
                foreach (var path in sources)
                {
                    token.ThrowIfCancellationRequested();
                    var top = PathRules.Basename(path);
                    if (string.Equals(relative, top, StringComparison.OrdinalIgnoreCase)) source = path;
                    else if (relative.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        source = Path.Combine(path, relative[(top.Length + 1)..]);
                    if (source is not null) break;
                }
            }
            yield return (source, target);
        }
    }

    private static (ConflictFileSnapshot Existing, string Suggested) ReadTarget(string target, bool single, CancellationToken token)
    {
        var item = Read(target);
        // The engine chooses the final name independently when it commits.
        if (!single || Path.GetDirectoryName(target) is not { } folder) return (item, "");
        return (item, AvailableName(Path.GetFileName(target),
            candidate => NativePath.Existence(Path.Combine(folder, candidate)), token, preview: true));
    }

    public static string NextName(string name, Func<string, bool> exists, CancellationToken token = default) =>
        AvailableName(name, path => exists(path) ? PathExistence.Exists : PathExistence.Missing, token);

    internal static string AvailableName(string name, Func<string, PathExistence> check,
        CancellationToken token, bool preview = false)
    {
        // Match the Rust keep-both policy, including dotfiles and extensions.
        // Budget eight lookups for a suggestion. Do not guess if the drive can't answer.
        var limit = preview ? 8 : 9999;
        var dot = name.LastIndexOf('.');
        var stem = dot > 0 ? name[..dot] : name;
        var extension = dot > 0 && dot < name.Length - 1 ? name[dot..] : "";
        for (var number = 1; number <= limit; number++)
        {
            token.ThrowIfCancellationRequested();
            var candidate = $"{stem} ({number}){extension}";
            var state = check(candidate);
            if (state == PathExistence.Missing) return candidate;
            if (state != PathExistence.Exists) break;
        }
        return "";
    }

    public static string Compare(ConflictFileSnapshot incoming, ConflictFileSnapshot existing)
    {
        if (incoming.ModifiedUtc is null || existing.ModifiedUtc is null) return "Comparison unavailable";
        if (incoming.Kind != existing.Kind) return "Different item types";
        if (incoming.ModifiedUtc is not { } left || existing.ModifiedUtc is not { } right) return "Comparison unavailable";
        if (left > right) return "Incoming item is newer";
        if (left < right) return "Existing item is newer";
        return incoming.Size is { } size && size == existing.Size
            ? "Same size and date; contents have not been compared" : "Same modification date";
    }

    private static ConflictFileSnapshot Read(string? path)
    {
        if (string.IsNullOrEmpty(path)) return new("Incoming path unavailable", "Unavailable", null, null);
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) return new(path, "Link", null, null);
            if ((attributes & FileAttributes.Directory) != 0) return new(path, "Folder", null, Directory.GetLastWriteTimeUtc(path));
            var info = new FileInfo(path);
            return new(path, "File", info.Length, info.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(path, "Metadata unavailable", null, null);
        }
    }
}
