using System.Globalization;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed record CollectionReport(SearchResult[] Available, IReadOnlyDictionary<string, string> Unavailable)
{
    public string Coverage => Unavailable.Count > 0
        ? $"{Unavailable.Count:N0} unavailable · Check paths in Collections. They stay in your list."
        : "References to originals · File actions affect the originals.";
}

/// <summary>Resolve paths only on request. Read directory metadata without opening a content stream.</summary>
public sealed class CollectionReader
{
    internal TimeSpan BatchTimeout { get; init; } = TimeSpan.FromSeconds(8);
    internal Func<string, SearchResult> Probe { get; init; } = ReadEntry;

    public Task<CollectionReport> ReadAsync(FileCollection collection, IProgress<int>? progress = null,
        CancellationToken token = default) =>
        Task.Run(() => ResolveAsync(collection.Checked().Paths, progress, token), token);

    private sealed record Check(SearchResult? Row, string? Error);

    private async Task<CollectionReport> ResolveAsync(string[] paths, IProgress<int>? progress, CancellationToken token)
    {
        // Group by volume before limiting concurrency. One dead share must not tie up the local workers.
        var groups = Enumerable.Range(0, paths.Length)
            .GroupBy(i => Path.GetPathRoot(paths[i])!, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key.StartsWith('\\'));
        var checks = new Check?[paths.Length];
        int completed = 0;
        await Parallel.ForEachAsync(groups, new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = 6 },
            async (group, ct) =>
            {
                bool stalled = false;
                foreach (var chunk in group.Chunk(1024))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!stalled)
                    {
                        try
                        {
                            await PathProbe.Shared.RunAsync(group.Key, stop =>
                            {
                                foreach (var index in chunk)
                                {
                                    stop.ThrowIfCancellationRequested();
                                    Check result;
                                    try { result = new(Probe(paths[index]), null); }
                                    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                                    { result = new(null, "Path not found"); }
                                    catch (UnauthorizedAccessException) { result = new(null, "Access denied"); }
                                    catch (Exception e) when (e is IOException or NotSupportedException or ArgumentException)
                                    { result = new(null, "Cannot read metadata"); }
                                    // A blocked call may return after this volume has timed out.
                                    Interlocked.CompareExchange(ref checks[index], result, null);
                                }
                                return Task.FromResult(true);
                            }, BatchTimeout, ct).ConfigureAwait(false);
                        }
                        catch (TimeoutException) { stalled = true; }
                    }
                    if (stalled)
                    {
                        var timeout = new Check(null, "Drive or share timed out");
                        foreach (var index in chunk) Interlocked.CompareExchange(ref checks[index], timeout, null);
                    }
                    progress?.Report(Interlocked.Add(ref completed, chunk.Length));
                }
            }).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var available = new List<SearchResult>(paths.Length);
        var unavailable = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < checks.Length; i++)
        {
            if (checks[i]?.Row is { } row) available.Add(row);
            else unavailable.Add(paths[i], checks[i]?.Error ?? "Unavailable");
        }
        return new([.. available], unavailable);
    }

    private static SearchResult ReadEntry(string path)
    {
        var info = new FileInfo(path);
        info.Refresh();
        var attributes = info.Attributes;
        if (attributes == (FileAttributes)(-1)) throw new FileNotFoundException();
        bool directory = attributes.HasFlag(FileAttributes.Directory);
        return new SearchResult
        {
            Path = path,
            Name = info.Name,
            IsDir = directory,
            Size = directory ? 0 : (ulong)info.Length,
            Modified = info.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture),
            Extension = directory ? "" : info.Extension.TrimStart('.').ToLowerInvariant(),
            MatchType = attributes.HasFlag(FileAttributes.ReparsePoint) ? "name-link" : "name",
        };
    }
}
