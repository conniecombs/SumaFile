namespace SimpleFile.PluginSdk;

/// <summary>
/// Optional extension of <see cref="IPluginHost.Panels"/> for a provider that has established
/// a connection. SumaFile supplies the actual file list, navigation and transfer controls.
/// </summary>
public interface IPluginFilePanes
{
    /// <summary>
    /// Opens a tab in the main window. On success ownership of the session moves to the host,
    /// which cancels outstanding requests and disposes it on disconnect, disable or shutdown.
    /// The plugin must dispose the session if this call fails.
    /// </summary>
    Task OpenFilePaneAsync(IPluginFileSession session, CancellationToken ct);
}

/// <summary>
/// A connected provider. Paths are case-sensitive, absolute, slash-separated provider paths.
/// Session IDs, secrets and connections stay inside the plugin. One operation is active at a time.
/// </summary>
public interface IPluginFileSession : IAsyncDisposable
{
    /// <summary>Human-readable connection name, with no credentials.</summary>
    string Name { get; }
    /// <summary>Transport label, for example SFTP.</summary>
    string Protocol { get; }
    /// <summary>True for connections without transport encryption.</summary>
    bool Insecure { get; }
    /// <summary>The first location shown in this tab.</summary>
    string StartPath { get; }
    /// <summary>List one folder. An inaccessible folder must return an error.</summary>
    Task<PluginFolder> ListAsync(string path, CancellationToken ct);
    /// <summary>Create a child of a folder.</summary>
    Task CreateFolderAsync(string parent, string name, CancellationToken ct);
    /// <summary>Rename one item within its parent.</summary>
    Task RenameAsync(string path, string name, CancellationToken ct);
    /// <summary>Delete only the selected paths after the host has obtained confirmation.</summary>
    Task DeleteAsync(IReadOnlyList<string> paths, CancellationToken ct);
    /// <summary>Transfer between the local drive and this session. A cancellation waits for the provider to settle.</summary>
    Task<PluginFileResult> TransferAsync(PluginFileTransfer transfer, IProgress<PluginFileProgress> progress, CancellationToken ct);
}

/// <summary>One folder, with an optional parent. Null means the top level.</summary>
/// <param name="Path">The absolute path reported by the server.</param>
/// <param name="Parent">The parent to visit on Up, or null at the root.</param>
/// <param name="Items">Immediate children of this folder.</param>
public sealed record PluginFolder(string Path, string? Parent, IReadOnlyList<PluginFileItem> Items);

/// <summary>Provider metadata for one immediate child. Modified is the provider's original timestamp.</summary>
/// <param name="Name">The original name, preserving whitespace and case.</param>
/// <param name="Path">Absolute path in the provider namespace.</param>
/// <param name="Directory">Whether the item is a folder.</param>
/// <param name="Size">Logical size in bytes.</param>
/// <param name="Modified">Last write time from the provider.</param>
/// <param name="Hidden">Whether to hide the item by default.</param>
/// <param name="Link">Whether the entry is a link.</param>
public sealed record PluginFileItem(string Name, string Path, bool Directory, ulong Size, string Modified, bool Hidden, bool Link);

/// <summary>How a transfer handles a file already present.</summary>
public enum PluginFileConflict
{
    /// <summary>Stop and report the conflict.</summary>
    Error,
    /// <summary>Keep the existing file.</summary>
    Skip,
    /// <summary>Choose an available sibling name.</summary>
    KeepBoth,
    /// <summary>Overwrite after explicit confirmation.</summary>
    Replace,
}

/// <summary>
/// Upload reads local paths. Download reads provider paths. Destination is the opposing folder.
/// Retry refers only to unfinished items of the previous identical request in this session.
/// </summary>
/// <param name="Upload">True for an upload from the local pane.</param>
/// <param name="Sources">Exact paths selected by the user.</param>
/// <param name="Destination">The receiving folder.</param>
/// <param name="Conflict">The decision for existing files.</param>
/// <param name="Retry">Limit this attempt to the unfinished part of the same request.</param>
public sealed record PluginFileTransfer(bool Upload, IReadOnlyList<string> Sources, string Destination,
    PluginFileConflict Conflict, bool Retry = false);

/// <summary>Counts reported by the provider; a zero total means unknown.</summary>
/// <param name="Bytes">Bytes completed.</param>
/// <param name="Total">Planned bytes, or zero when unknown.</param>
/// <param name="Files">File count completed.</param>
/// <param name="Item">The current item.</param>
public sealed record PluginFileProgress(ulong Bytes, ulong Total, ulong Files, string Item)
{
    /// <summary>Payload bytes streamed, including retries and excluding skips. Absent for providers without this counter.</summary>
    public ulong? Transferred { get; init; }
}

/// <summary>Receipt counts and the first error, if any. No private connection details are required.</summary>
/// <param name="Completed">Files committed.</param>
/// <param name="Skipped">Items skipped.</param>
/// <param name="Failed">Items that failed.</param>
/// <param name="Cancelled">Whether the operation stopped on request.</param>
/// <param name="CanRetry">Whether a retry can reuse this session’s receipts.</param>
/// <param name="Problem">The first error, when present.</param>
public sealed record PluginFileResult(int Completed, int Skipped, int Failed, bool Cancelled, bool CanRetry, string? Problem);
