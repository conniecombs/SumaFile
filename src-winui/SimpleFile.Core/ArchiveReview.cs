using SimpleFile.Ipc;

namespace SimpleFile.Core;

public enum ArchiveDisposition { Normal, Renamed, Skipped, Blocked }
public enum ArchiveOrder { Stored, Path, Largest, Changes }

public sealed record ArchiveMember(string Path, string? Output, bool IsDirectory, ulong Bytes, ArchiveDisposition Disposition)
{
    public bool ShowDestination => Disposition != ArchiveDisposition.Normal;
    public string StoredName => ArchiveReview.DisplayName(Path);
    public string Destination => Disposition switch
    {
        ArchiveDisposition.Renamed => "→  " + ArchiveReview.DisplayName(Output!),
        ArchiveDisposition.Blocked => "Cannot extract",
        ArchiveDisposition.Skipped => "Skipped link or special entry",
        _ => ""
    };
    public string Size => IsDirectory ? "Folder" :
        Disposition is ArchiveDisposition.Blocked or ArchiveDisposition.Skipped ? "—" : EntryPresentation.FormatFileSize(Bytes);
    public string Description => Destination.Length == 0 ? StoredName : $"{StoredName}\n{Destination}";
}

/// <summary>Review the service's actual path plan. A name absent from the browsing
/// list cannot be assumed extractable without a corresponding safe output name.</summary>
public sealed class ArchiveReview
{
    private readonly string? _revision;

    /// <summary>Hold a read-only handle during inspection and verify the exact
    /// reviewed file again when a queued extraction starts.</summary>
    public static Task<ArchiveReview> LoadAsync(FileOperationService operations, string path, CancellationToken token) =>
        Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            using var source = FileRevision.OpenOrdinaryFile(path);
            var revision = FileRevision.Read(path);
            var info = await operations.ListArchiveAsync(path, token).ConfigureAwait(false);
            if (!PathRules.PathsEqual(info.Path, path))
                throw new IOException("The archive service returned a different path.");
            FileRevision.Require(path, revision);
            return new ArchiveReview(info, revision);
        }, token);

    public Task ExtractAsync(FileOperationService operations, string destination,
        IProgress<ProgressUpdate> progress, Action<string>? started, CancellationToken token) =>
        Task.Run(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (!CanExtract || _revision is null)
                throw new IOException(BlockedReason ?? "Review the archive before extracting it.");
            using var source = FileRevision.OpenOrdinaryFile(Info.Path);
            FileRevision.Require(Info.Path, _revision);
            await operations.ExtractArchiveTrackedAsync(Info.Path, destination, progress, started, token).ConfigureAwait(false);
        }, token);

    public ArchiveInfo Info { get; }
    public int ExtractableCount => Info.Entries.Count + Info.RenamedEntries.Count;
    public int TotalCount => Info.Entries.Count + Info.UnsafeEntries.Count + Info.SkippedEntries.Count;
    public string? BlockedReason { get; }
    public bool CanExtract => BlockedReason is null && ExtractableCount != 0;
    public bool NeedsReview => !CanExtract || Info.RenamedEntries.Count != 0 || Info.SkippedEntries.Count != 0;
    public string Contents => $"{ExtractableCount:N0} {(ExtractableCount == 1 ? "entry" : "entries")}  ·  {EntryPresentation.FormatFileSize(Info.TotalSize)} unpacked";
    public string Packed => $"{EntryPresentation.FormatFileSize(Info.CompressedSize)} packed";
    public string Notice
    {
        get
        {
            if (BlockedReason is not null) return DisplayName(BlockedReason);
            if (!CanExtract) return "This archive has no files or folders to extract.";
            var notes = new List<string>();
            if (Info.RenamedEntries.Count > 0)
                notes.Add($"{Info.RenamedEntries.Count:N0} renamed for Windows");
            if (Info.SkippedEntries.Count > 0)
                notes.Add(Info.SkippedEntries.Count == 1 ? "1 link or special entry skipped" : $"{Info.SkippedEntries.Count:N0} links or special entries skipped");
            return string.Join("  ·  ", notes);
        }
    }

    public ArchiveReview(ArchiveInfo info) : this(info, null) { }

    private ArchiveReview(ArchiveInfo info, string? revision)
    {
        Info = info;
        _revision = revision;
        if (!string.IsNullOrWhiteSpace(info.BlockedReason))
            BlockedReason = info.BlockedReason;
        else if (info.UnsafeEntries.Count != info.RenamedEntries.Count ||
                 !info.UnsafeEntries.SequenceEqual(info.RenamedEntries.Select(x => x.Path), StringComparer.Ordinal) ||
                 info.RenamedEntries.Any(x => string.IsNullOrWhiteSpace(x.Output)))
            BlockedReason = "Some archive paths have no safe output name. Extraction is unavailable.";
    }

    public IReadOnlyList<ArchiveMember> Members(string? search = null, ArchiveOrder order = ArchiveOrder.Stored,
        bool changesOnly = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string fragment = search?.Trim() ?? "";
        var matches = new List<ArchiveMember>();
        bool Matches(string path) => fragment.Length == 0 || path.Contains(fragment, StringComparison.OrdinalIgnoreCase);
        if (!changesOnly)
        {
            foreach (var entry in Info.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (Matches(entry.Path)) matches.Add(new(entry.Path, null, entry.IsDir, entry.Size, ArchiveDisposition.Normal));
            }
        }
        if (BlockedReason is null)
        {
            foreach (var entry in Info.RenamedEntries)
            {
                token.ThrowIfCancellationRequested();
                if (Matches(entry.Path) || Matches(entry.Output))
                    matches.Add(new(entry.Path, entry.Output, entry.IsDir, entry.Size, ArchiveDisposition.Renamed));
            }
        }
        else
        {
            foreach (var name in Info.UnsafeEntries)
            {
                token.ThrowIfCancellationRequested();
                if (Matches(name)) matches.Add(new(name, null, false, 0, ArchiveDisposition.Blocked));
            }
        }
        foreach (var name in Info.SkippedEntries)
        {
            token.ThrowIfCancellationRequested();
            if (Matches(name)) matches.Add(new(name, null, false, 0, ArchiveDisposition.Skipped));
        }
        token.ThrowIfCancellationRequested();
        var result = order switch
        {
            ArchiveOrder.Largest => matches.OrderByDescending(x => x.Bytes).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToList(),
            ArchiveOrder.Path => matches.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToList(),
            ArchiveOrder.Changes => matches.OrderByDescending(x => x.Disposition).ToList(),
            _ => matches
        };
        token.ThrowIfCancellationRequested();
        return result;
    }

    public static string DisplayName(string value)
    {
        if (!value.Any(NeedsEscape)) return value;
        var result = new System.Text.StringBuilder();
        foreach (var ch in value)
        {
            if (NeedsEscape(ch)) result.Append($"\\u{(int)ch:X4}");
            else result.Append(ch);
        }
        return result.ToString();
    }

    private static bool NeedsEscape(char c) => char.IsControl(c) || c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069';
}
