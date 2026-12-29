using System.Text.Json.Serialization;

namespace SimpleFile.Ipc;

public sealed class FileEntry
{
    // Personal metadata belongs to this window. It never accompanies an IPC entry or a plugin request.
    [JsonIgnore] public FileAnnotation? Annotation { get; set; }
    [JsonIgnore] public Tag[]? Labels { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("is_dir")]
    public bool IsDir { get; set; }

    [JsonPropertyName("is_symlink")]
    public bool IsSymlink { get; set; }

    [JsonPropertyName("is_hidden")]
    public bool IsHidden { get; set; }

    [JsonPropertyName("is_system")]
    public bool IsSystem { get; set; }

    [JsonPropertyName("size")]
    public ulong Size { get; set; }

    [JsonPropertyName("modified")]
    public string Modified { get; set; } = "";

    [JsonPropertyName("extension")]
    public string Extension { get; set; } = "";

    [JsonPropertyName("permissions")]
    public string? Permissions { get; set; }

    [JsonPropertyName("symlink_target")]
    public string? SymlinkTarget { get; set; }

    /// <summary>
    /// Retired: the service always leaves it null. Git status moved to the
    /// <c>com.sumafile.git</c> plugin's row decorations in phase 4; the property
    /// stays so the v1 wire format and the binary listing frame keep their shape.
    /// </summary>
    [JsonPropertyName("git_status")]
    public string? GitStatus { get; set; }

    [JsonPropertyName("itemCount")]
    public ulong? ItemCount { get; set; }

    /// <summary>Creation time in the form of <see cref="Modified"/>, or empty when unknown.</summary>
    [JsonPropertyName("created")]
    public string Created { get; set; } = "";

    /// <summary>Last access time in the form of <see cref="Modified"/>, or empty when unknown.</summary>
    [JsonPropertyName("accessed")]
    public string Accessed { get; set; } = "";

    /// <summary>Explorer's attribute letters (R H S A C E O T, L for a reparse point), or empty.</summary>
    [JsonPropertyName("attributes")]
    public string Attributes { get; set; } = "";

    /// <summary>
    /// What kind of link the entry is: <c>symbolic-file</c>, <c>symbolic-folder</c>, <c>junction</c> or
    /// <c>mount-point</c> (a drive mounted into the folder); null for anything that is not a link.
    /// </summary>
    [JsonPropertyName("link_kind")]
    public string? LinkKind { get; set; }

    /// <summary>Whether a link's target is there: <c>ok</c>, <c>broken</c> or <c>not-checked</c>; null for anything that is not a link.</summary>
    [JsonPropertyName("link_state")]
    public string? LinkState { get; set; }

    /// <summary>
    /// The lazy column values read for this entry so far, by fact kind (see <c>get_entry_facts</c>); null until one
    /// arrives. Replaced whole on every write, so a reader never sees a dictionary being changed.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, EntryFact>? Facts { get; set; }

    /// <summary>The fact of <paramref name="kind"/> for this entry, in whatever state it settled, or null when none was read.</summary>
    public EntryFact? FactFor(string kind) =>
        Facts is { } facts && facts.TryGetValue(kind, out var fact) ? fact : null;
}

public sealed class DirectoryListing
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("parent")]
    public string? Parent { get; set; }

    [JsonPropertyName("entries")]
    public List<FileEntry> Entries { get; set; } = [];

    [JsonPropertyName("is_network")]
    public bool IsNetwork { get; set; }
}

/// <summary>
/// The folder a pane shows and the order and filter it wants from the service-held view of it
/// (<c>open_listing_view</c>). The service sorts and filters; the pane reads the rows in pages.
/// </summary>
public sealed class ListingViewRequest
{
    /// <summary>The pane's view: opening it again replaces (or, for the same folder, re-sorts) the pane's view.</summary>
    public required string ViewId { get; init; }

    public required string Path { get; init; }

    /// <summary><c>name</c>, <c>size</c>, <c>modified</c>, <c>extension</c> or <c>type</c>.</summary>
    public string SortBy { get; init; } = "name";

    public bool SortAscending { get; init; } = true;

    public bool FoldersFirst { get; init; } = true;

    /// <summary>False leaves out Hidden and System entries and names that start with a dot.</summary>
    public bool IncludeHidden { get; init; } = true;

    /// <summary>A case-insensitive substring of the name, or blank.</summary>
    public string Filter { get; init; } = "";

    /// <summary>The culture names sort in, for example <c>en-US</c>.</summary>
    public string Locale { get; init; } = "";

    /// <summary>Numbers in names sort by their value: <c>file2</c> before <c>file10</c>.</summary>
    public bool NumericNames { get; init; }

    /// <summary>The rows of the first page.</summary>
    public uint PageSize { get; init; }

    /// <summary>Enumerate the folder again even when the view already shows it.</summary>
    public bool Reload { get; init; }

    /// <summary>
    /// Only re-sort and re-filter the view the pane already has of this folder. The service enumerates nothing and
    /// fails when the view shows another folder; unlike a navigation, the request does not supersede an open that is
    /// still under way.
    /// </summary>
    public bool Reuse { get; init; }

    /// <summary>This request as one that only re-sorts the view the pane already has (<see cref="Reuse"/>).</summary>
    public ListingViewRequest ForTheViewShown() => new()
    {
        ViewId = ViewId,
        Path = Path,
        SortBy = SortBy,
        SortAscending = SortAscending,
        FoldersFirst = FoldersFirst,
        IncludeHidden = IncludeHidden,
        Filter = Filter,
        Locale = Locale,
        NumericNames = NumericNames,
        PageSize = PageSize,
        Reuse = true,
    };

    /// <summary>True when both requests ask for the same rows in the same order.</summary>
    public bool SameViewAs(ListingViewRequest? other) =>
        other is not null
        && string.Equals(SortBy, other.SortBy, StringComparison.OrdinalIgnoreCase)
        && SortAscending == other.SortAscending
        && FoldersFirst == other.FoldersFirst
        && IncludeHidden == other.IncludeHidden
        && string.Equals(Filter.Trim(), other.Filter.Trim(), StringComparison.Ordinal)
        && string.Equals(Locale, other.Locale, StringComparison.OrdinalIgnoreCase)
        && NumericNames == other.NumericNames;
}

public sealed class SessionCacheStats
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("count")] public int Count { get; set; }
    [JsonPropertyName("max_entries")] public int MaxEntries { get; set; }
    [JsonPropertyName("estimated_bytes")] public long EstimatedBytes { get; set; }
    [JsonPropertyName("max_bytes")] public long MaxBytes { get; set; }
    [JsonPropertyName("hits")] public long Hits { get; set; }
    [JsonPropertyName("misses")] public long Misses { get; set; }
    [JsonPropertyName("evictions")] public long Evictions { get; set; }
    [JsonPropertyName("bypasses")] public long Bypasses { get; set; }
}

public sealed class ListingPositions
{
    [JsonPropertyName("revision")]
    public ulong Revision { get; set; }
    [JsonPropertyName("total")]
    public uint Total { get; set; }
    [JsonPropertyName("positions")]
    public uint[] Positions { get; set; } = [];
}

/// <summary>Rows <c>Offset..Offset + Entries.Count</c> of the <c>Total</c> rows a listing view shows, as of <c>Revision</c>.</summary>
public sealed class ListingViewPage
{
    [JsonPropertyName("view_id")]
    public string ViewId { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("parent")]
    public string? Parent { get; set; }

    [JsonPropertyName("is_network")]
    public bool IsNetwork { get; set; }

    [JsonPropertyName("total")]
    public uint Total { get; set; }

    [JsonPropertyName("revision")]
    public ulong Revision { get; set; }

    [JsonPropertyName("offset")]
    public uint Offset { get; set; }

    [JsonPropertyName("entries")]
    public List<FileEntry> Entries { get; set; } = [];
}

/// <summary>
/// One row change of a listing view. <c>Kind</c> is <c>remove</c>, <c>insert</c> or <c>update</c>;
/// <c>Index</c> is the row, counted after the changes before this one in the same delta.
/// </summary>
public sealed class ListingViewChange
{
    public const string Remove = "remove";
    public const string Insert = "insert";
    public const string Update = "update";

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    [JsonPropertyName("index")]
    public uint Index { get; set; }

    [JsonPropertyName("entry")]
    public FileEntry? Entry { get; set; }

    /// <summary>
    /// On the <c>insert</c> or <c>update</c> of an entry that was renamed inside the folder: the name it had. The
    /// client makes it the path it had, as it does for the entry's own path, so what is held for that path (the
    /// selection) moves to the entry.
    /// </summary>
    [JsonPropertyName("renamed_from")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RenamedFrom { get; set; }
}

/// <summary>
/// What changed in a listing view between <c>BaseRevision</c> and <c>Revision</c>. <c>Reset</c> means
/// too much changed to list: the rows must be read again.
/// </summary>
public sealed class ListingViewDelta
{
    [JsonPropertyName("view_id")]
    public string ViewId { get; set; } = "";

    [JsonPropertyName("base_revision")]
    public ulong BaseRevision { get; set; }

    [JsonPropertyName("revision")]
    public ulong Revision { get; set; }

    [JsonPropertyName("total")]
    public uint Total { get; set; }

    [JsonPropertyName("reset")]
    public bool Reset { get; set; }

    [JsonPropertyName("refresh_error")]
    public string? RefreshError { get; set; }

    [JsonPropertyName("changes")]
    public List<ListingViewChange> Changes { get; set; } = [];
}

public sealed class ListDirectoryOptions
{
    [JsonPropertyName("mode")]
    public string Mode { get; init; } = "full";

    [JsonPropertyName("finalEntries")]
    public bool? FinalEntries { get; init; }

    [JsonPropertyName("sortBy")]
    public string? SortBy { get; init; }

    [JsonPropertyName("sortAscending")]
    public bool? SortAscending { get; init; }

    [JsonPropertyName("filter")]
    public string? Filter { get; init; }

    [JsonPropertyName("includeHidden")]
    public bool? IncludeHidden { get; init; }
}

public sealed class DirectoryListingChunk
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("parent")]
    public string? Parent { get; set; }

    [JsonPropertyName("entries")]
    public List<FileEntry> Entries { get; set; } = [];

    [JsonPropertyName("chunk_index")]
    public uint ChunkIndex { get; set; }

    [JsonPropertyName("done")]
    public bool Done { get; set; }

    [JsonPropertyName("is_network")]
    public bool IsNetwork { get; set; }
}

public sealed class DirectoryListingChunkNotification
{
    [JsonPropertyName("requestId")]
    public int RequestId { get; set; }

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("parent")]
    public string? Parent { get; set; }

    [JsonPropertyName("entries")]
    public List<FileEntry> Entries { get; set; } = [];

    [JsonPropertyName("chunk_index")]
    public uint ChunkIndex { get; set; }

    [JsonPropertyName("done")]
    public bool Done { get; set; }

    [JsonPropertyName("is_network")]
    public bool IsNetwork { get; set; }

    public DirectoryListingChunk ToChunk()
    {
        return new DirectoryListingChunk
        {
            Path = Path,
            Parent = Parent,
            Entries = Entries,
            ChunkIndex = ChunkIndex,
            Done = Done,
            IsNetwork = IsNetwork,
        };
    }
}

public sealed class DriveInfo
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("drive_type")]
    public string DriveType { get; set; } = "";

    [JsonPropertyName("file_system")]
    public string? FileSystem { get; set; }

    [JsonPropertyName("total_space")]
    public ulong TotalSpace { get; set; }

    [JsonPropertyName("free_space")]
    public ulong FreeSpace { get; set; }

    [JsonPropertyName("remote_path")]
    public string? RemotePath { get; set; }

    [JsonPropertyName("drive_status")]
    public string DriveStatus { get; set; } = "";

    [JsonPropertyName("status_detail")]
    public string? StatusDetail { get; set; }
}

public sealed class ProgressUpdate
{
    [JsonPropertyName("operation_id")]
    public string OperationId { get; set; } = "";

    [JsonPropertyName("operation_type")]
    public string OperationType { get; set; } = "";

    [JsonPropertyName("current")]
    public ulong Current { get; set; }

    [JsonPropertyName("total")]
    public ulong Total { get; set; }

    [JsonPropertyName("current_files")]
    public ulong CurrentFiles { get; set; }

    [JsonPropertyName("total_files")]
    public ulong TotalFiles { get; set; }

    [JsonPropertyName("current_item")]
    public string CurrentItem { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    /// <summary>
    /// Bytes written to destinations in this pass so far, a count that only grows: a file copied again is counted
    /// again. The speed is measured on it. Files skipped, found already at the destination or moved by renaming them
    /// count toward <see cref="Current"/>, not toward it.
    /// </summary>
    [JsonPropertyName("transferred")]
    public ulong Transferred { get; set; }
}

public sealed class ActiveFile
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";
    [JsonPropertyName("current")]
    public ulong Current { get; set; }
    [JsonPropertyName("total")]
    public ulong Total { get; set; }
    /// <summary>
    /// True while the file's worker waits for Windows to flush the file to the drive; its bytes do not move meanwhile.
    /// </summary>
    [JsonPropertyName("saving")]
    public bool Saving { get; set; }
}

public sealed class TuningUpdate
{
    [JsonPropertyName("operation_id")]
    public string OperationId { get; set; } = "";
    [JsonPropertyName("mode")]
    public string Mode { get; set; } = "automatic";
    [JsonPropertyName("concurrency")]
    public int Concurrency { get; set; }
    [JsonPropertyName("explanation")]
    public string Explanation { get; set; } = "";
    [JsonPropertyName("active_files")]
    public ActiveFile[] ActiveFiles { get; set; } = [];
    /// <summary>
    /// The folders being read at once at the source while the pass reads folders; 0 otherwise.
    /// </summary>
    [JsonPropertyName("scan_source")]
    public int ScanSource { get; set; }
    /// <summary>
    /// The folders being read at once at the destination while the pass reads folders; 0 otherwise.
    /// </summary>
    [JsonPropertyName("scan_destination")]
    public int ScanDestination { get; set; }
    /// <summary>
    /// The folders the pass has not read because an earlier pass finished them (its saved scan said so).
    /// </summary>
    [JsonPropertyName("scan_skipped")]
    public ulong ScanSkipped { get; set; }
}

public sealed class FileChangeEvent
{
    /// <summary>
    /// The kind that reports a watched folder itself, <see cref="Path"/>, as no longer there: deleted, renamed or
    /// moved, or its volume left. The service has stopped watching it.
    /// </summary>
    public const string Gone = "gone";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    /// <summary>
    /// <c>create</c>, <c>modify</c>, <c>remove</c> or <c>rename</c> for an entry of a watched folder;
    /// <c>modify</c> with the path of a watched folder itself when more changed there than is listed; or
    /// <see cref="Gone"/>.
    /// </summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";
}

public sealed class SearchResult
{
    // The batch callback can change its copy. Preserve the service's final rows.
    internal SearchResult Snapshot() => (SearchResult)MemberwiseClone();

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("is_dir")]
    public bool IsDir { get; set; }

    [JsonPropertyName("size")]
    public ulong Size { get; set; }

    [JsonPropertyName("modified")]
    public string Modified { get; set; } = "";

    [JsonPropertyName("extension")]
    public string Extension { get; set; } = "";

    [JsonPropertyName("match_type")]
    public string MatchType { get; set; } = "";

    [JsonPropertyName("hit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ContentHit? Hit { get; set; }
}

public sealed class SearchResultsBatchEvent
{
    [JsonPropertyName("search_id")]
    public string? SearchId { get; set; }

    [JsonPropertyName("results")]
    public SearchResult[] Results { get; set; } = [];
}

public sealed class SearchCompleteEvent
{
    [JsonPropertyName("unreadable")]
    public long Unreadable { get; set; }
    [JsonPropertyName("depth_excluded")]
    public long DepthExcluded { get; set; }
    [JsonPropertyName("content_skipped")]
    public long ContentSkipped { get; set; }
    [JsonPropertyName("limited")]
    public bool Limited { get; set; }

    [JsonPropertyName("search_id")]
    public string? SearchId { get; set; }

    [JsonPropertyName("count")]
    public int Count { get; set; }
}

public sealed record ContentHit
{
    [JsonPropertyName("line")] public uint Line { get; init; }
    [JsonPropertyName("before")] public string Before { get; init; } = "";
    [JsonPropertyName("matched")] public string Matched { get; init; } = "";
    [JsonPropertyName("byte_offset")] public uint ByteOffset { get; init; }
    [JsonPropertyName("byte_length")] public uint ByteLength { get; init; }
    [JsonPropertyName("sha256")] public string Sha256 { get; init; } = "";
    [JsonPropertyName("after")] public string After { get; init; } = "";
}

public sealed record SearchRules
{
    [JsonPropertyName("mode")] public string Mode { get; init; } = "wildcard";
    [JsonPropertyName("kind")] public string Kind { get; init; } = "all";
    [JsonPropertyName("exclude")] public string Exclude { get; init; } = "";
    [JsonPropertyName("text")] public string Text { get; init; } = "";
    [JsonPropertyName("text_regex")] public bool TextRegex { get; init; }
    [JsonPropertyName("whole_words")] public bool WholeWords { get; init; }
    [JsonPropertyName("line_search")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LineSearch { get; init; }
}

public sealed class SearchOptions
{
    [JsonPropertyName("rules")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SearchRules? Rules { get; set; }

    /// <summary>Only for this invocation. Never saved with a smart folder.</summary>
    [JsonIgnore]
    public SearchCompleteEvent? Coverage { get; set; }

    [JsonPropertyName("query")]
    public string Query { get; set; } = "";

    [JsonPropertyName("search_path")]
    public string SearchPath { get; set; } = "";

    [JsonPropertyName("case_sensitive")]
    public bool CaseSensitive { get; set; }

    [JsonPropertyName("include_hidden")]
    public bool IncludeHidden { get; set; }

    [JsonPropertyName("file_types")]
    public string[]? FileTypes { get; set; }

    [JsonPropertyName("max_results")]
    public int? MaxResults { get; set; }

    [JsonPropertyName("max_depth")]
    public int? MaxDepth { get; set; }

    [JsonPropertyName("search_id")]
    public string? SearchId { get; set; }

    [JsonPropertyName("content_search")]
    public bool ContentSearch { get; set; }

    [JsonPropertyName("min_size")]
    public ulong? MinSize { get; set; }

    [JsonPropertyName("max_size")]
    public ulong? MaxSize { get; set; }

    [JsonPropertyName("date_after")]
    public string? DateAfter { get; set; }

    [JsonPropertyName("date_before")]
    public string? DateBefore { get; set; }
}

public sealed class TreeNode
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";
    [JsonPropertyName("has_children")]
    public bool HasChildren { get; set; }
    [JsonPropertyName("children")]
    public List<TreeNode> Children { get; set; } = [];
}

public sealed class FolderMetrics
{
    [JsonPropertyName("size")]
    public ulong Size { get; set; }

    [JsonPropertyName("item_count")]
    public ulong ItemCount { get; set; }

    [JsonPropertyName("subdirectories")]
    public List<TreeNode> Subdirectories { get; set; } = [];

    /// <summary>Files at every depth below the folder.</summary>
    [JsonPropertyName("total_files")]
    public ulong TotalFiles { get; set; }

    /// <summary>Folders at every depth below the folder.</summary>
    [JsonPropertyName("total_folders")]
    public ulong TotalFolders { get; set; }
}

public sealed class RenameRequest
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";
    [JsonPropertyName("new_name")]
    public string NewName { get; set; } = "";

    [JsonPropertyName("reviewed_revision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReviewedRevision { get; set; }
}

/// <summary>One immutable attempt outcome in the isolated local copy pilot.</summary>
public sealed record LocalCopyReceipt
{
    [JsonPropertyName("operationId")]
    public required string OperationId { get; init; }
    [JsonPropertyName("attemptId")]
    public required string AttemptId { get; init; }
    [JsonPropertyName("receiptId")]
    public required string ReceiptId { get; init; }
    [JsonPropertyName("intentDigest")]
    public required string IntentDigest { get; init; }
    [JsonPropertyName("sequence")]
    public required long Sequence { get; init; }
    [JsonPropertyName("status")]
    public required string Status { get; init; }
    [JsonPropertyName("reason")]
    public required string Reason { get; init; }
    [JsonPropertyName("source")]
    public required string Source { get; init; }
    [JsonPropertyName("sourceRevision")]
    public required string SourceRevision { get; init; }
    [JsonPropertyName("destination")]
    public required string Destination { get; init; }
    [JsonPropertyName("revision")]
    public string? Revision { get; init; }
    [JsonPropertyName("undoEligible")]
    public required bool UndoEligible { get; init; }
}

/// <summary>Read-only view of one isolated queue ticket at a service epoch and high-water mark.</summary>
public sealed record LocalCopySnapshot
{
    [JsonPropertyName("operationId")]
    public required string OperationId { get; init; }
    [JsonPropertyName("epoch")]
    public required string Epoch { get; init; }
    [JsonPropertyName("highWater")]
    public required long HighWater { get; init; }
    [JsonPropertyName("state")]
    public required string State { get; init; }
    [JsonPropertyName("receiptCount")]
    public required int ReceiptCount { get; init; }
    [JsonPropertyName("receipt")]
    public required LocalCopyReceipt? Receipt { get; init; }
    [JsonPropertyName("acknowledged")]
    public required bool Acknowledged { get; init; }
}

/// <summary>One immutable change in profile order. Only terminal changes carry a receipt.</summary>
public sealed record LocalCopyChange
{
    [JsonPropertyName("sequence")]
    public required long Sequence { get; init; }
    [JsonPropertyName("operationId")]
    public required string OperationId { get; init; }
    [JsonPropertyName("state")]
    public required string State { get; init; }
    [JsonPropertyName("receipt")]
    public required LocalCopyReceipt? Receipt { get; init; }
}

/// <summary>A contiguous page of profile changes through a fixed high-water mark.</summary>
public sealed record LocalCopyPage
{
    [JsonPropertyName("epoch")]
    public required string Epoch { get; init; }
    [JsonPropertyName("highWater")]
    public required long HighWater { get; init; }
    [JsonPropertyName("nextSequence")]
    public required long NextSequence { get; init; }
    [JsonPropertyName("hasMore")]
    public required bool HasMore { get; init; }
    [JsonPropertyName("entries")]
    public required LocalCopyChange[] Entries { get; init; }
    [JsonPropertyName("activeOperations")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? ActiveOperations { get; init; }
}

/// <summary>Latest advisory sample for one copy. Read the durable receipt for its outcome.</summary>
public sealed record LocalCopyProgress
{
    [JsonPropertyName("epoch")]
    public required string Epoch { get; init; }
    [JsonPropertyName("operationId")]
    public required string OperationId { get; init; }
    [JsonPropertyName("active")]
    public required bool Active { get; init; }
    [JsonPropertyName("sample")]
    public required long Sample { get; init; }
    [JsonPropertyName("bytesTransferred")]
    public required long BytesTransferred { get; init; }
    [JsonPropertyName("totalBytes")]
    public required long TotalBytes { get; init; }
}

/// <summary>A requested pause becomes effective only once the worker reports Paused.</summary>
public sealed record LocalCopyPause
{
    [JsonPropertyName("epoch")]
    public required string Epoch { get; init; }
    [JsonPropertyName("operationId")]
    public required string OperationId { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("active")]
    public required bool Active { get; init; }
    [JsonPropertyName("requested")]
    public required bool Requested { get; init; }
    [JsonPropertyName("paused")]
    public required bool Paused { get; init; }
}

/// <summary>Current Undo or Redo state, independent of the immutable copy receipt.</summary>
public sealed record LocalCopyHistory
{
    [JsonPropertyName("epoch")]
    public required string Epoch { get; init; }
    [JsonPropertyName("operationId")]
    public required string OperationId { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("state")]
    public required string State { get; init; }
    [JsonPropertyName("commandId")]
    public required string? CommandId { get; init; }
    [JsonPropertyName("revision")]
    public required string? Revision { get; init; }
}

/// <summary>Exact source and destination revisions reviewed for a create-only copy.</summary>
public sealed record LocalCopyConflict
{
    [JsonPropertyName("epoch")]
    public required string Epoch { get; init; }
    [JsonPropertyName("operationId")]
    public required string OperationId { get; init; }
    [JsonPropertyName("conflictId")]
    public required string ConflictId { get; init; }
    [JsonPropertyName("version")]
    public required string Version { get; init; }
    [JsonPropertyName("sourceRevision")]
    public required string SourceRevision { get; init; }
    [JsonPropertyName("destinationRevision")]
    public required string DestinationRevision { get; init; }
}

/// <summary>Admission and drain state for the shared copy profile.</summary>
public sealed record LocalCopyAdmission
{
    [JsonPropertyName("epoch")]
    public required string Epoch { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("frozen")]
    public required bool Frozen { get; init; }
    [JsonPropertyName("drained")]
    public required bool Drained { get; init; }
    [JsonPropertyName("capacityBlock")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CapacityBlock { get; init; }
}

public sealed class TransferResult
{
    [JsonPropertyName("revision")]
    public string? Revision { get; set; }
    [JsonPropertyName("source")]
    public string Source { get; set; } = "";
    [JsonPropertyName("destination")]
    public string Destination { get; set; } = "";

    [JsonPropertyName("streams_omitted")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StreamsOmitted { get; set; }

    [JsonPropertyName("changes")]
    public TransferChanges? Changes { get; set; }

    [JsonIgnore]
    public bool CanUndo => Changes is null || Changes.Files.Length != 0
        || Changes.CreatedDirectories.Length != 0 || Changes.RemovedSourceDirectories.Length != 0;
}

public sealed class TransferChanges
{
    [JsonPropertyName("revisions")]
    public string[] Revisions { get; set; } = [];
    [JsonPropertyName("files")]
    public string[] Files { get; set; } = [];
    [JsonPropertyName("directory_revisions")]
    public string[] DirectoryRevisions { get; set; } = [];
    [JsonPropertyName("created_dirs")]
    public string[] CreatedDirectories { get; set; } = [];
    [JsonPropertyName("removed_source_dirs")]
    public string[] RemovedSourceDirectories { get; set; } = [];
    [JsonPropertyName("streamed_paths")]
    public int StreamedPaths { get; set; }
}

public sealed class TransferResultChunk
{
    [JsonPropertyName("operation_id")]
    public string OperationId { get; set; } = "";
    [JsonPropertyName("field")]
    public string? Field { get; set; }
    [JsonPropertyName("offset")]
    public int? Offset { get; set; }
    [JsonPropertyName("results")]
    public TransferResult[] Results { get; set; } = [];
    [JsonPropertyName("skipped")]
    public TransferResult[] Skipped { get; set; } = [];
    [JsonPropertyName("failed")]
    public TransferFailure[] Failed { get; set; } = [];
    [JsonPropertyName("pending")]
    public string[] Pending { get; set; } = [];
    [JsonPropertyName("kept_files")]
    public TransferKept[] KeptFiles { get; set; } = [];
}

public sealed class TransferChangeChunk
{
    [JsonPropertyName("offset")]
    public int? Offset { get; set; }
    [JsonPropertyName("operation_id")]
    public string OperationId { get; set; } = "";
    [JsonPropertyName("result_index")]
    public int ResultIndex { get; set; }
    [JsonPropertyName("field")]
    public string Field { get; set; } = "";
    [JsonPropertyName("paths")]
    public string[] Paths { get; set; } = [];
}

/// <summary>
/// One path of a call that goes on past a path it cannot handle (<c>move_to_trash_each</c>,
/// <c>restore_recycle_bin_each</c>): the call answers one for each path, in the order given.
/// </summary>
public sealed class PathOutcome
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    /// <summary>What the path became: its Recycle Bin item, or where it was restored. Null when not known.</summary>
    [JsonPropertyName("result")]
    public string? Result { get; set; }

    /// <summary>Why the path was not done; null when it was.</summary>
    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonIgnore]
    public bool Done => Error is null;
}

public sealed class TransferFailure
{
    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    /// <summary>The exact path the item was headed for; a targeted retry sends it back verbatim.</summary>
    [JsonPropertyName("destination")]
    public string Destination { get; set; } = "";

    /// <summary>"conflict", "streams_unsupported", "cancelled", "uncertain", or "error".</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "error";

    [JsonPropertyName("error")]
    public string Error { get; set; } = "";

    [JsonIgnore]
    public bool IsConflict => string.Equals(Kind, "conflict", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One file to transfer again to an exact destination with its own conflict action.</summary>
public sealed class TransferItemRequest
{
    [JsonPropertyName("allowStreamLoss")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowStreamLoss { get; set; }

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("destination")]
    public string Destination { get; set; } = "";

    /// <summary>"error", "skip", "replace", "keep-both", or "create-only" for exclusive replay.</summary>
    [JsonPropertyName("action")]
    public string Action { get; set; } = "error";
}

public sealed class TransferBatchOutcome
{
    [JsonPropertyName("stream_counts")]
    public Dictionary<string, int>? StreamCounts { get; set; }

    [JsonPropertyName("operation_id")]
    public string OperationId { get; set; } = "";

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [JsonPropertyName("committed")]
    public TransferResult[] Committed { get; set; } = [];

    [JsonPropertyName("skipped")]
    public TransferResult[] Skipped { get; set; } = [];

    [JsonPropertyName("failed")]
    public TransferFailure[] Failed { get; set; } = [];

    [JsonPropertyName("pending")]
    public string[] Pending { get; set; } = [];

    /// <summary>
    /// The large files the pass did not finish and left on the drive to be continued. Absent, and so empty,
    /// when it kept none.
    /// </summary>
    [JsonPropertyName("kept_files")]
    public TransferKept[] KeptFiles { get; set; } = [];
}

/// <summary>
/// A file that was kept to be continued: <see cref="Bytes"/> of it are on the drive under a temporary name,
/// and the next transfer of <see cref="Source"/> to <see cref="Destination"/> goes on from there.
/// </summary>
public sealed class TransferKept
{
    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    /// <summary>
    /// The path the file is written for, as its record has it. For Keep both that is the free name it was
    /// given, not the name that was taken. Cleanup requires both receipt fields as well as this path.
    /// </summary>
    [JsonPropertyName("destination")]
    public string Destination { get; set; } = "";

    [JsonPropertyName("bytes")]
    public ulong Bytes { get; set; }

    [JsonPropertyName("recordId")]
    public string RecordId { get; set; } = "";

    [JsonPropertyName("generation")]
    public ulong Generation { get; set; }
}

public sealed class FilePreview
{
    [JsonPropertyName("file_type")]
    public string FileType { get; set; } = "";

    [JsonPropertyName("mime_type")]
    public string MimeType { get; set; } = "";

    [JsonPropertyName("size")]
    public ulong Size { get; set; }

    [JsonPropertyName("content")]
    public string? Content { get; set; }

    [JsonPropertyName("encoding")]
    public string? Encoding { get; set; }
}

public sealed class ThumbnailResult
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("data")]
    public byte[]? Data { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

/// <summary>An encoded picture for the preview pane, from the file service's media process.</summary>
public sealed class EncodedImage
{
    /// <summary><c>jpeg</c> or <c>png</c>.</summary>
    [JsonPropertyName("format")]
    public string Format { get; set; } = "";

    [JsonPropertyName("width")]
    public uint Width { get; set; }

    [JsonPropertyName("height")]
    public uint Height { get; set; }

    [JsonPropertyName("data")]
    public byte[] Data { get; set; } = [];
}

/// <summary>
/// The video thumbnails the file service's video process has decoded since the service started. A thumbnail
/// that came from the disk cache was not decoded and is not counted.
/// </summary>
public sealed class MediaStatus
{
    /// <summary>Thumbnails whose frame the graphics card decoded.</summary>
    [JsonPropertyName("videoHardware")]
    public ulong VideoHardware { get; set; }

    /// <summary>Thumbnails whose frame the processor decoded.</summary>
    [JsonPropertyName("videoSoftware")]
    public ulong VideoSoftware { get; set; }

    /// <summary>
    /// Why the processor last decoded one: <c>turned_off</c>, <c>no_device</c>, <c>no_hardware_decoder</c> or
    /// <c>hardware_failed</c>. Null when it never has.
    /// </summary>
    [JsonPropertyName("lastSoftwareReason")]
    public string? LastSoftwareReason { get; set; }
}

/// <summary>
/// What the file service cleaned up, at its start, from transfers that were cut short: by a crash, a kill or
/// a power cut. All zero and empty when there was nothing to do, and on every request after the first.
/// </summary>
public sealed class InterruptedTransfers
{
    /// <summary>Interrupted steps that cannot be offered as an ordinary transfer.</summary>
    [JsonPropertyName("reviewRequired")]
    public int ReviewRequired { get; set; }

    /// <summary>Interrupted jobs requiring review in the saved queue.</summary>
    [JsonPropertyName("queueReview")]
    public int QueueReview { get; set; }

    /// <summary>Moved files whose last step was lost, now under their final names.</summary>
    [JsonPropertyName("finishedMoves")]
    public int FinishedMoves { get; set; }

    /// <summary>Partial files, and files a finished Replace had moved aside, that were deleted.</summary>
    [JsonPropertyName("removed")]
    public int Removed { get; set; }

    /// <summary>Files an interrupted Replace had moved aside, put back under their names.</summary>
    [JsonPropertyName("restored")]
    public int Restored { get; set; }

    /// <summary>
    /// The first of the files left where they are because they may be the only copy: at most twenty.
    /// <see cref="KeptCount"/> counts them all.
    /// </summary>
    [JsonPropertyName("kept")]
    public string[] Kept { get; set; } = [];

    /// <summary>How many files were kept.</summary>
    [JsonPropertyName("keptCount")]
    public int KeptCount { get; set; }

    /// <summary>
    /// Where the first of the interrupted transfers went whose folders cannot be reached now: at most twenty.
    /// The service looks again at every start and names each transfer at one start only.
    /// </summary>
    [JsonPropertyName("unreachable")]
    public string[] Unreachable { get; set; } = [];

    /// <summary>How many interrupted transfers' folders cannot be reached.</summary>
    [JsonPropertyName("unreachableCount")]
    public int UnreachableCount { get; set; }

    /// <summary>
    /// The first of the folders that are there and could not be cleaned up, at most twenty; service.log says
    /// why. Each transfer's are named at one start only.
    /// </summary>
    [JsonPropertyName("failed")]
    public string[] Failed { get; set; } = [];

    /// <summary>How many folders could not be cleaned up.</summary>
    [JsonPropertyName("failedCount")]
    public int FailedCount { get; set; }

    /// <summary>
    /// The first of the names a Replace left empty when it stopped: the file that had the name is in the
    /// Recycle Bin, and the new file did not get there. At most twenty; <see cref="RecycledCount"/> counts
    /// them all.
    /// </summary>
    [JsonPropertyName("recycled")]
    public string[] Recycled { get; set; } = [];

    /// <summary>How many replaced files are in the Recycle Bin with nothing under their names.</summary>
    [JsonPropertyName("recycledCount")]
    public int RecycledCount { get; set; }

    /// <summary>
    /// The transfers that can be continued, at most twenty: those that were cut short (a crash, a kill, a
    /// power cut) and were cleaned up now, each told at one start only, and those with large files that were
    /// kept to be continued, told at every start for as long as one of the files is there.
    /// </summary>
    [JsonPropertyName("resumable")]
    public ResumableTransfer[] Resumable { get; set; } = [];
}

/// <summary>
/// One drive a transfer reads from or writes to, as <c>transfer_drives</c> answers it. The queue of the
/// Transfers window starts tasks by these: a hard disk takes one task at a time.
/// </summary>
public sealed class TransferDrive
{
    /// <summary>What tells the drive from every other: tasks with a drive of the same ID share it.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    /// <summary>"ssd", "hdd", "removable", "optical", "network" or "unknown".</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    /// <summary>The drive as the user names it: <c>E:\</c>, <c>\\nas\media</c>.</summary>
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";
}

/// <summary>
/// A transfer that can be continued: what the app sends to start it, with the selected items that are left
/// and the large files that were kept to be continued.
/// </summary>
public sealed class ResumableTransfer
{
    /// <summary>"copy" or "move".</summary>
    [JsonPropertyName("operation")]
    public string Operation { get; set; } = "";

    /// <summary>The folder the transfer went into.</summary>
    [JsonPropertyName("destination")]
    public string Destination { get; set; } = "";

    /// <summary>
    /// Each selected item whose source is still there, with the path it goes to. Empty for a transfer that is
    /// continued for its kept files only.
    /// </summary>
    [JsonPropertyName("items")]
    public TransferItemRequest[] Items { get; set; } = [];

    /// <summary>
    /// The large files of the transfer that were kept to be continued, each with the path it is written for
    /// and how much of it is on the drive.
    /// </summary>
    [JsonPropertyName("keptFiles")]
    public TransferKept[] KeptFiles { get; set; } = [];

    /// <summary>How many bytes of the kept files are on the drive.</summary>
    [JsonPropertyName("keptBytes")]
    public ulong KeptBytes { get; set; }

    /// <summary>
    /// The transfer was not cut short, or was offered as cut short at an earlier start: it is continued for
    /// its kept files alone.
    /// </summary>
    [JsonPropertyName("ended")]
    public bool Ended { get; set; }
}

/// <summary>What <c>discard_kept_files</c> answers: how many kept files were deleted, and their bytes.</summary>
public sealed class KeptFilesDiscarded
{
    [JsonPropertyName("files")]
    public int Files { get; set; }

    [JsonPropertyName("bytes")]
    public ulong Bytes { get; set; }

    [JsonPropertyName("stale")]
    public int Stale { get; set; }

    [JsonPropertyName("busy")]
    public int Busy { get; set; }

    [JsonPropertyName("failed")]
    public int Failed { get; set; }
}

/// <summary>
/// What <c>compare_with_progress</c> answers: every selected item compared with what the destination holds
/// under its name, through its subfolders, from the listings of both sides. Nothing was copied or changed.
/// </summary>
public sealed class TransferComparison
{
    [JsonPropertyName("free_bytes")]
    public ulong? FreeBytes { get; set; }
    [JsonPropertyName("allocation_unit")]
    public ulong? AllocationUnit { get; set; }

    /// <summary>One for each selected item, in the order they were given.</summary>
    [JsonPropertyName("items")]
    public ComparedItem[] Items { get; set; } = [];

    /// <summary>All of them together.</summary>
    [JsonPropertyName("total")]
    public ComparisonCounts Total { get; set; } = new();

    /// <summary>The folders read at the source.</summary>
    [JsonPropertyName("folders")]
    public ulong Folders { get; set; }

    /// <summary>The files read at the source.</summary>
    [JsonPropertyName("files")]
    public ulong Files { get; set; }
}

/// <summary>One selected item of a comparison, with the path it was compared with.</summary>
public sealed class ComparedItem
{
    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("destination")]
    public string Destination { get; set; } = "";

    [JsonPropertyName("counts")]
    public ComparisonCounts Counts { get; set; } = new();
}

/// <summary>
/// The entries of a source by class, by size and modification time, and what the destination holds besides.
/// </summary>
public sealed class ComparisonCounts
{
    /// <summary>No entry of the name at the destination.</summary>
    [JsonPropertyName("missing")]
    public ComparisonClass Missing { get; set; } = new();

    /// <summary>A file of the name, of another size.</summary>
    [JsonPropertyName("differentSize")]
    public ComparisonClass DifferentSize { get; set; } = new();

    /// <summary>The same size, and times more than two seconds apart.</summary>
    [JsonPropertyName("otherTime")]
    public ComparisonClass OtherTime { get; set; } = new();

    /// <summary>The same size, and times within two seconds.</summary>
    [JsonPropertyName("same")]
    public ComparisonClass Same { get; set; } = new();

    /// <summary>A folder where the source has a file, a file where it has a folder, or a link at either side.</summary>
    [JsonPropertyName("inTheWay")]
    public ComparisonClass InTheWay { get; set; } = new();

    /// <summary>Files the source does not have.</summary>
    [JsonPropertyName("onlyThere")]
    public ComparisonClass OnlyThere { get; set; } = new();

    /// <summary>Folders of the source the destination does not have, empty ones too. A copy would make them.</summary>
    [JsonPropertyName("missingFolders")]
    public ulong MissingFolders { get; set; }

    /// <summary>Folders the source does not have. They are counted, and not looked into.</summary>
    [JsonPropertyName("foldersOnlyThere")]
    public ulong FoldersOnlyThere { get; set; }

    /// <summary>The folders, at either side, whose listing failed.</summary>
    [JsonPropertyName("unreadable")]
    public ComparisonUnreadable Unreadable { get; set; } = new();
}

/// <summary>The files of one class of a comparison: how many, how large together, and up to 100 of their paths.</summary>
public sealed class ComparisonClass
{
    [JsonPropertyName("space")]
    public ulong Space { get; set; }

    [JsonPropertyName("files")]
    public ulong Files { get; set; }

    [JsonPropertyName("bytes")]
    public ulong Bytes { get; set; }

    [JsonPropertyName("examples")]
    public string[] Examples { get; set; } = [];
}

/// <summary>The folders a comparison could not list, and the first of them with its reason.</summary>
public sealed class ComparisonUnreadable
{
    [JsonPropertyName("folders")]
    public ulong Folders { get; set; }

    [JsonPropertyName("first")]
    public string? First { get; set; }
}

public sealed class RetryFile
{
    [JsonPropertyName("source")] public string Source { get; set; } = "";
    [JsonPropertyName("saved")] public ulong Saved { get; set; }
}

public sealed class Occupied
{
    [JsonPropertyName("source")] public int Source { get; set; }
    [JsonPropertyName("bytes")] public ulong Bytes { get; set; }
    [JsonPropertyName("space")] public ulong Space { get; set; }
}

/// <summary>
/// What <c>preflight_transfer</c> answers: the sources counted, the destination's volume described, and what
/// is in the way of the transfer.
/// </summary>
public sealed class TransferPreflight
{
    /// <summary>Files found in the sources.</summary>
    [JsonPropertyName("files")]
    public ulong Files { get; set; }

    /// <summary>Their bytes.</summary>
    [JsonPropertyName("bytes")]
    public ulong Bytes { get; set; }

    /// <summary>Whether the sources were walked to the end; when not, the figures are of what was seen.</summary>
    [JsonPropertyName("complete")]
    public bool Complete { get; set; }

    /// <summary>
    /// The bytes the destination's volume has to take for names that are free there: none for what a move within
    /// one volume renames.
    /// </summary>
    [JsonPropertyName("neededBytes")]
    public ulong NeededBytes { get; set; }

    /// <summary>
    /// Files whose names are taken at the destination already; not in <see cref="NeededBytes"/>. Skip writes nothing
    /// for them, while Replace and Keep both need room for them too.
    /// </summary>
    [JsonPropertyName("takenFiles")]
    public ulong TakenFiles { get; set; }

    /// <summary>The bytes of <see cref="TakenFiles"/>, as the sources hold them.</summary>
    [JsonPropertyName("takenBytes")]
    public ulong TakenBytes { get; set; }

    [JsonPropertyName("allocationUnit")] public ulong? AllocationUnit { get; set; }
    [JsonPropertyName("neededSpace")] public ulong NeededSpace { get; set; }
    [JsonPropertyName("takenSpace")] public ulong TakenSpace { get; set; }
    [JsonPropertyName("occupied")] public Occupied[] Occupied { get; set; } = [];

    /// <summary>The bytes free to the user there; null when the volume did not say.</summary>
    [JsonPropertyName("freeBytes")]
    public ulong? FreeBytes { get; set; }

    /// <summary>The destination's file system ("NTFS", "FAT32"); empty when the volume did not say.</summary>
    [JsonPropertyName("fileSystem")]
    public string FileSystem { get; set; } = "";

    /// <summary>The largest file that file system holds, when it has such a limit.</summary>
    [JsonPropertyName("maxFileBytes")]
    public ulong? MaxFileBytes { get; set; }

    /// <summary>What is in the way; empty when nothing is.</summary>
    [JsonPropertyName("findings")]
    public TransferFinding[] Findings { get; set; } = [];

    /// <summary>
    /// What earlier passes over these sources and this destination saved of the folders they finished: one
    /// entry for each answer under which a copy that begins now would go by it. Empty for a move, and when
    /// nothing is saved.
    /// </summary>
    [JsonPropertyName("savedScans")]
    public SavedScans[] SavedScans { get; set; } = [];
}

/// <summary>What the scans earlier passes saved say of a copy that begins under one answer, in short.</summary>
public sealed class SavedScans
{
    /// <summary>The answer for files that are there (the copy's conflictAction) this entry is for.</summary>
    [JsonPropertyName("answer")]
    public string Answer { get; set; } = "";

    /// <summary>How many of the selected folders have a saved scan such a copy would go by.</summary>
    [JsonPropertyName("selected")]
    public ulong Selected { get; set; }

    /// <summary>How many of those are whole: a copy that goes by the scan reads nothing of them.</summary>
    [JsonPropertyName("whole")]
    public ulong Whole { get; set; }

    /// <summary>The folders the scans call finished or whole.</summary>
    [JsonPropertyName("folders")]
    public ulong Folders { get; set; }

    /// <summary>
    /// When the oldest of their marks was made, in seconds since 1970. A copy that goes by an earlier scan
    /// carries its marks, and their age, into its own.
    /// </summary>
    [JsonPropertyName("since")]
    public ulong Since { get; set; }
}

/// <summary>One thing in the way of a transfer.</summary>
public sealed class TransferFinding
{
    /// <summary>"no_space", "too_large" or "not_writable".</summary>
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    /// <summary>The files concerned.</summary>
    [JsonPropertyName("count")]
    public ulong Count { get; set; }

    /// <summary>Their bytes.</summary>
    [JsonPropertyName("bytes")]
    public ulong Bytes { get; set; }

    /// <summary>The first of them, as paths.</summary>
    [JsonPropertyName("examples")]
    public string[] Examples { get; set; } = [];

    /// <summary>For "not_writable", the system's reason.</summary>
    [JsonPropertyName("detail")]
    public string Detail { get; set; } = "";
}

public sealed class Checksums
{
    [JsonPropertyName("md5")]
    public string Md5 { get; set; } = "";

    [JsonPropertyName("sha1")]
    public string Sha1 { get; set; } = "";

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";
}

public sealed class ImageMetadata
{
    [JsonPropertyName("width")]
    public uint Width { get; set; }

    [JsonPropertyName("height")]
    public uint Height { get; set; }

    [JsonPropertyName("exif")]
    public List<string[]> Exif { get; set; } = [];
}

public sealed class FileMetadata
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    [JsonPropertyName("summary")]
    public string? Summary { get; set; }

    [JsonPropertyName("fields")]
    public List<string[]> Fields { get; set; } = [];
}

public sealed class DiffRow
{
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    [JsonPropertyName("left_line")]
    public int? LeftLine { get; set; }

    [JsonPropertyName("right_line")]
    public int? RightLine { get; set; }

    [JsonPropertyName("left_text")]
    public string? LeftText { get; set; }

    [JsonPropertyName("right_text")]
    public string? RightText { get; set; }
}

public sealed class BinaryDiffRow
{
    [JsonPropertyName("offset")]
    public ulong Offset { get; set; }

    [JsonPropertyName("left_hex")]
    public string LeftHex { get; set; } = "";

    [JsonPropertyName("right_hex")]
    public string RightHex { get; set; } = "";

    [JsonPropertyName("left_ascii")]
    public string LeftAscii { get; set; } = "";

    [JsonPropertyName("right_ascii")]
    public string RightAscii { get; set; } = "";

    [JsonPropertyName("different")]
    public bool Different { get; set; }
}

public sealed class FileComparison
{
    [JsonPropertyName("left_path")]
    public string LeftPath { get; set; } = "";

    [JsonPropertyName("right_path")]
    public string RightPath { get; set; } = "";

    [JsonPropertyName("left_name")]
    public string LeftName { get; set; } = "";

    [JsonPropertyName("right_name")]
    public string RightName { get; set; } = "";

    [JsonPropertyName("left_size")]
    public ulong LeftSize { get; set; }

    [JsonPropertyName("right_size")]
    public ulong RightSize { get; set; }

    [JsonPropertyName("identical")]
    public bool Identical { get; set; }

    [JsonPropertyName("added")]
    public int Added { get; set; }

    [JsonPropertyName("removed")]
    public int Removed { get; set; }

    [JsonPropertyName("changed")]
    public int Changed { get; set; }

    [JsonPropertyName("comparison_type")]
    public string ComparisonType { get; set; } = "text";

    [JsonPropertyName("compared_bytes")]
    public ulong? ComparedBytes { get; set; }

    [JsonPropertyName("different_bytes")]
    public ulong? DifferentBytes { get; set; }

    [JsonPropertyName("first_difference")]
    public ulong? FirstDifference { get; set; }

    [JsonPropertyName("binary_rows_truncated")]
    public bool BinaryRowsTruncated { get; set; }

    [JsonPropertyName("rows")]
    public List<DiffRow> Rows { get; set; } = [];

    [JsonPropertyName("binary_rows")]
    public List<BinaryDiffRow> BinaryRows { get; set; } = [];
}

public sealed class ArchiveEntry
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("is_dir")]
    public bool IsDir { get; set; }

    [JsonPropertyName("size")]
    public ulong Size { get; set; }

    [JsonPropertyName("compressed_size")]
    public ulong CompressedSize { get; set; }
}

public sealed class ArchiveNameChange
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("output")]
    public string Output { get; set; } = "";

    [JsonPropertyName("is_dir")]
    public bool IsDir { get; set; }

    [JsonPropertyName("size")]
    public ulong Size { get; set; }
}

public sealed class ArchiveInfo
{
    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("format")]
    public string Format { get; set; } = "";

    [JsonPropertyName("entries")]
    public List<ArchiveEntry> Entries { get; set; } = [];

    [JsonPropertyName("unsafe_entries")]
    public List<string> UnsafeEntries { get; set; } = [];

    [JsonPropertyName("renamed_entries")]
    public List<ArchiveNameChange> RenamedEntries { get; set; } = [];

    [JsonPropertyName("skipped_entries")]
    public List<string> SkippedEntries { get; set; } = [];

    [JsonPropertyName("blocked_reason")]
    public string? BlockedReason { get; set; }

    [JsonPropertyName("total_size")]
    public ulong TotalSize { get; set; }

    [JsonPropertyName("compressed_size")]
    public ulong CompressedSize { get; set; }
}

public sealed class ArchiveFormatCapability
{
    [JsonPropertyName("format")]
    public string Format { get; set; } = "";

    [JsonPropertyName("extension")]
    public string Extension { get; set; } = "";

    [JsonPropertyName("can_list")]
    public bool CanList { get; set; }

    [JsonPropertyName("can_extract")]
    public bool CanExtract { get; set; }

    [JsonPropertyName("can_create")]
    public bool CanCreate { get; set; }

    [JsonPropertyName("can_modify")]
    public bool CanModify { get; set; }

    [JsonPropertyName("engine")]
    public string Engine { get; set; } = "";

    [JsonPropertyName("note")]
    public string? Note { get; set; }
}

public sealed class ArchiveCapabilities
{
    [JsonPropertyName("formats")]
    public List<ArchiveFormatCapability> Formats { get; set; } = [];
}

public sealed record LabelChange
{
    [JsonPropertyName("paths")] public string[] Paths { get; init; } = [];
    [JsonPropertyName("before")] public long[] Before { get; init; } = [];
    [JsonPropertyName("after")] public long[] After { get; init; } = [];
}

public sealed record FileAnnotation
{
    [JsonPropertyName("path")] public string Path { get; init; } = "";
    [JsonPropertyName("rating")] public int Rating { get; init; }
    [JsonPropertyName("note")] public string Note { get; init; } = "";
}

public sealed class LabelAssignment
{
    [JsonPropertyName("path")] public string Path { get; init; } = "";
    [JsonPropertyName("id")] public long Id { get; init; }
}

public sealed class LabelPage
{
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("next")] public long Next { get; init; }
    [JsonPropertyName("unchanged")] public bool Unchanged { get; init; }
    [JsonPropertyName("tags")] public Tag[] Tags { get; init; } = [];
    [JsonPropertyName("items")] public LabelAssignment[] Items { get; init; } = [];
}

public sealed class AnnotationPage
{
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("next")] public long Next { get; init; }
    [JsonPropertyName("unchanged")] public bool Unchanged { get; init; }
    [JsonPropertyName("items")] public FileAnnotation[] Items { get; init; } = [];
}

public sealed record AnnotationChange
{
    [JsonPropertyName("paths")] public string[] Paths { get; init; } = [];
    [JsonPropertyName("before_rating")] public int BeforeRating { get; init; }
    [JsonPropertyName("before_note")] public string BeforeNote { get; init; } = "";
    [JsonPropertyName("rating")] public int Rating { get; init; }
    [JsonPropertyName("note")] public string Note { get; init; } = "";
}

public sealed class Tag
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("color")] public string Color { get; set; } = "";
}

public sealed class SmartFolder
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("icon")] public string? Icon { get; set; }
    [JsonPropertyName("search_options")] public SearchOptions SearchOptions { get; set; } = new();
}

public sealed class CleanupFile
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("size")] public ulong Size { get; set; }
    [JsonPropertyName("revision")] public string? Revision { get; set; }
}

public sealed class DuplicateGroup
{
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
    [JsonPropertyName("files")] public List<string> Files { get; set; } = [];
    [JsonPropertyName("size")] public ulong Size { get; set; }
    [JsonPropertyName("modified_ms")] public List<ulong> ModifiedMs { get; set; } = [];
}

public sealed class CleanupResult
{
    [JsonPropertyName("large_files")] public List<CleanupFile> LargeFiles { get; set; } = [];
    [JsonPropertyName("duplicates")] public List<DuplicateGroup> Duplicates { get; set; } = [];
    [JsonPropertyName("scanned_files")] public ulong ScannedFiles { get; set; }
}

public sealed class DuplicateScanOptions
{
    /// <summary>Every folder to scan, the first of them included; the scan's directory alone when null.</summary>
    [JsonPropertyName("directories")] public string[]? Directories { get; set; }
    [JsonPropertyName("minSize")] public ulong? MinSize { get; set; }
    [JsonPropertyName("maxSize")] public ulong? MaxSize { get; set; }
    /// <summary>The bytes read at each end of a file for the quick look.</summary>
    [JsonPropertyName("partialHashBytes")] public ulong? PartialHashBytes { get; set; }
    [JsonPropertyName("maxDepth")] public int? MaxDepth { get; set; }
    [JsonPropertyName("excludePatterns")] public string[]? ExcludePatterns { get; set; }
    [JsonPropertyName("includeExtensions")] public string[]? IncludeExtensions { get; set; }
    [JsonPropertyName("excludeExtensions")] public string[]? ExcludeExtensions { get; set; }
    [JsonPropertyName("skipHidden")] public bool? SkipHidden { get; set; }
    [JsonPropertyName("followLinks")] public bool? FollowLinks { get; set; }
    /// <summary><c>content</c> (the default), <c>size_and_name</c> or <c>name</c>.</summary>
    [JsonPropertyName("matchBy")] public string? MatchBy { get; set; }
    [JsonPropertyName("acrossFoldersOnly")] public bool? AcrossFoldersOnly { get; set; }
    [JsonPropertyName("useCache")] public bool? UseCache { get; set; }
    [JsonPropertyName("networkMode")] public bool? NetworkMode { get; set; }
}

public sealed class DuplicateCheckFile
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public ulong Size { get; set; }
    [JsonPropertyName("modified")] public string Modified { get; set; } = "";
    /// <summary>Milliseconds since 1970; 0 when unknown.</summary>
    [JsonPropertyName("modified_ms")] public ulong ModifiedMs { get; set; }
    /// <summary>Which of the scan's folders (<see cref="DuplicateCheckResult.Roots"/>) it is in.</summary>
    [JsonPropertyName("root")] public uint Root { get; set; }
    /// <summary>Its hash came from the hash cache: it is read again before an action.</summary>
    [JsonPropertyName("from_cache")] public bool FromCache { get; set; }
}

public sealed class DuplicateCheckGroup
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
    [JsonPropertyName("size")] public ulong Size { get; set; }
    [JsonPropertyName("files")] public List<DuplicateCheckFile> Files { get; set; } = [];
    [JsonPropertyName("wasted_bytes")] public ulong WastedBytes { get; set; }
    /// <summary>Compared by content. A group matched by name is not, and no action is taken on it.</summary>
    [JsonPropertyName("confirmed")] public bool Confirmed { get; set; }
}

public sealed class DuplicateCheckResult
{
    [JsonPropertyName("groups")] public List<DuplicateCheckGroup> Groups { get; set; } = [];
    [JsonPropertyName("scanned_files")] public ulong ScannedFiles { get; set; }
    [JsonPropertyName("candidate_files")] public ulong CandidateFiles { get; set; }
    [JsonPropertyName("hashed_files")] public ulong HashedFiles { get; set; }
    [JsonPropertyName("skipped_files")] public ulong SkippedFiles { get; set; }
    [JsonPropertyName("errors")] public List<string> Errors { get; set; } = [];
    [JsonPropertyName("total_reclaimable_bytes")] public ulong TotalReclaimableBytes { get; set; }
    [JsonPropertyName("cached_files")] public ulong CachedFiles { get; set; }
    [JsonPropertyName("roots")] public List<string> Roots { get; set; } = [];
    [JsonPropertyName("match_by")] public string MatchBy { get; set; } = "content";
}

/// <summary>A file of a group as the scan found it, for the check before an action.</summary>
public sealed class DuplicateFileAsScanned
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("size")] public ulong Size { get; set; }
    [JsonPropertyName("modifiedMs")] public ulong ModifiedMs { get; set; }
    [JsonPropertyName("checkContent")] public bool CheckContent { get; set; }
}

/// <summary>A group of copies: the ones that stay and the ones an action is for.</summary>
public sealed class DuplicateGroupToCheck
{
    [JsonPropertyName("hash")] public string Hash { get; set; } = "";
    [JsonPropertyName("keep")] public List<DuplicateFileAsScanned> Keep { get; set; } = [];
    [JsonPropertyName("actOn")] public List<DuplicateFileAsScanned> ActOn { get; set; } = [];
}

public sealed class DuplicateGroupCheck
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
}

/// <summary>A link the file service made: its path, and its own identity for Undo.</summary>
public sealed class CreatedLink
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("identity")] public string? Identity { get; set; }
}

/// <summary>What Properties says about a link (kind, targets, state) or about a file's names.</summary>
public sealed class LinkInfo
{
    [JsonPropertyName("kind")] public string? Kind { get; set; }
    [JsonPropertyName("target")] public string? Target { get; set; }
    [JsonPropertyName("resolved_target")] public string? ResolvedTarget { get; set; }
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("name_count")] public uint? NameCount { get; set; }
    [JsonPropertyName("other_names")] public List<string>? OtherNames { get; set; }
}

public sealed class HardLinkOutcome
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("error")] public string? Error { get; set; }
}

public sealed class AppAboutInfo
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("identifier")] public string Identifier { get; set; } = "";
    [JsonPropertyName("os")] public string Os { get; set; } = "";
    [JsonPropertyName("arch")] public string Arch { get; set; } = "";
    [JsonPropertyName("authors")] public string Authors { get; set; } = "";
    [JsonPropertyName("repository")] public string Repository { get; set; } = "";
}

public sealed record UpdateOffer(
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("channel")] string? Channel,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("size")] long Size)
{
    // Bound by the service when it checked the running Setup copy.
    [JsonPropertyName("installationSha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstallationSha256 { get; init; }

    // Attached after the user accepts and the workspace is saved.
    [JsonPropertyName("profileSha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileSha256 { get; init; }
    [JsonPropertyName("transfersSha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TransfersSha256 { get; init; }
}

public sealed class UpdateInfo
{
    [JsonPropertyName("version")] public string Version { get; set; } = "";
    [JsonPropertyName("date")] public string? Date { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }
    [JsonPropertyName("installable")] public bool Installable { get; set; }
    [JsonPropertyName("installation_sha256")] public string? InstallationSha256 { get; set; }
    [JsonPropertyName("channel")] public string? Channel { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    [JsonPropertyName("size")] public ulong? Size { get; set; }
}

/// <summary>One lazy-column value for one entry; see <c>get_entry_facts</c>.</summary>
public sealed class EntryFact
{
    public const string Ready = "ready";
    public const string None = "none";
    public const string Unsupported = "unsupported";
    public const string Failed = "failed";

    /// <summary>The file was left alone: reading it would download it from a cloud folder.</summary>
    public const string OnlineOnly = "online-only";

    [JsonPropertyName("path")]
    public string Path { get; set; } = "";

    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";

    /// <summary>ready, none, unsupported or failed.</summary>
    [JsonPropertyName("state")]
    public string State { get; set; } = "";

    [JsonPropertyName("text")]
    public string Text { get; set; } = "";

    /// <summary>What the column sorts by: pixels, seconds, pages, bytes, or unix milliseconds for a date.</summary>
    [JsonPropertyName("sort")]
    public double? Sort { get; set; }
}

public sealed class EntryFactsBatch
{
    [JsonPropertyName("request_id")]
    public string RequestId { get; set; } = "";

    [JsonPropertyName("facts")]
    public List<EntryFact> Facts { get; set; } = [];
}

public sealed class EntryFactsResult
{
    [JsonPropertyName("request_id")]
    public string RequestId { get; set; } = "";

    [JsonPropertyName("settled")]
    public uint Settled { get; set; }
}
