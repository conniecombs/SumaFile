using SimpleFile.PluginSdk;

namespace SumaFile.Remote.Model;

/// <summary>
/// Adapts a single connection to the main file panes. Keeps the authorization and protocol
/// within the plugin. No local file path is constructed from a remote name in the UI.
/// </summary>
public sealed class RemoteFileSession : IPluginFileSession
{
    private readonly IRemoteBackend _backend;
    private readonly string _sessionId;
    private PluginFolder? _initial;
    private int _disposed;
    private PluginFileTransfer? _previous;
    private string[] _unfinished = [];
    private readonly Dictionary<string, FinishedFile> _receipts = new(StringComparer.Ordinal);

    public string Name { get; }
    public string StartPath { get; }
    public string Protocol { get; }
    public bool Insecure { get; }

    private RemoteFileSession(IRemoteBackend backend, RemoteProfile profile, RemoteManagerViewModel connected)
    {
        _backend = backend;
        _sessionId = connected.CurrentSession!.SessionId;
        Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Host : profile.Name;
        Protocol = profile.Protocol.ToUpperInvariant();
        Insecure = RemoteManagerViewModel.IsInsecureProfile(profile);
        StartPath = connected.RemotePath;
        _initial = Map(StartPath, connected.RemoteEntries);
    }

    public static async Task<RemoteFileSession?> ConnectAsync(IRemoteBackend backend, RemoteProfile profile, string? secret,
        Func<ConnectOutcome, Task<string?>> askTrust, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connection = new RemoteManagerViewModel(backend, new LocalFolderSource()) { SelectedProfile = profile };
        try
        {
            var outcome = await connection.ConnectSelectedProfileAsync(secret, ct);
            if (outcome.IsHostKeyProblem)
            {
                var decision = await askTrust(outcome);
                if (string.IsNullOrEmpty(decision)) return null;
                if (decision != (outcome.UntrustedFingerprint ?? outcome.MismatchActual))
                    throw new InvalidOperationException("The approved fingerprint differs from the server key.");
                outcome = await connection.TrustFingerprintAndConnectAsync(decision, ct, secret);
            }
            if (!outcome.Connected || connection.CurrentSession is null)
                throw new IOException(outcome.Error ?? "Could not establish a session.");
            ct.ThrowIfCancellationRequested();
            return new(backend, profile, connection);
        }
        catch
        {
            if (connection.CurrentSession != null)
            {
                try { await connection.DisconnectAsync(CancellationToken.None); }
                catch (Exception) { /* Keep the original connection failure. */ }
            }
            throw;
        }
    }

    private static PluginFolder Map(string path, IEnumerable<RemoteFileEntry> entries)
    {
        var normalized = path.TrimEnd('/');
        var slash = normalized.LastIndexOf('/');
        string? parent = normalized.Length == 0 ? null : slash <= 0 ? "/" : normalized[..slash];
        return new(path, parent, entries.Select(item => new PluginFileItem(item.Name, item.Path, item.IsDir,
            item.Size, item.Modified, item.IsHidden, item.IsSymlink)).ToArray());
    }

    private string Session
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            return _sessionId;
        }
    }

    public async Task<PluginFolder> ListAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _initial, null) is { } initial && path == initial.Path) return initial;
        var result = await _backend.ListDirectoryAsync(Session, path, ct).ConfigureAwait(false);
        return Map(result.Path, result.Entries);
    }

    public Task CreateFolderAsync(string parent, string name, CancellationToken ct) =>
        _backend.CreateDirectoryAsync(Session, parent, name, ct);

    public Task RenameAsync(string path, string name, CancellationToken ct) =>
        _backend.RenameEntryAsync(Session, path, name, ct);

    public async Task DeleteAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var deleted = await _backend.DeleteEntriesAsync(Session, paths, ct).ConfigureAwait(false);
        if (paths.Except(deleted, StringComparer.Ordinal).Any())
            throw new IOException("Some selected items could not be deleted. Refresh to check the folder.");
    }

    public async Task<PluginFileResult> TransferAsync(PluginFileTransfer transfer,
        IProgress<PluginFileProgress> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var compare = transfer.Upload ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        if (transfer.Retry)
        {
            if (_previous is null || _unfinished.Length == 0 || transfer.Upload != _previous.Upload
                || _previous.Destination != transfer.Destination || _previous.Conflict != transfer.Conflict
                || !_previous.Sources.SequenceEqual(transfer.Sources, compare))
                throw new InvalidOperationException("This request no longer matches the previous transfer.");
        }
        else
        {
            _previous = transfer with { Sources = transfer.Sources.ToArray() };
            _unfinished = transfer.Sources.Distinct(compare).ToArray();
            _receipts.Clear();
        }
        if (_unfinished.Length == 0 || string.IsNullOrWhiteSpace(transfer.Destination))
            throw new InvalidOperationException("Choose items and a destination first.");

        var request = new RemoteTransferRequest
        {
            RemoteSessionId = Session,
            Direction = transfer.Upload ? "upload" : "download",
            Sources = _unfinished,
            Destination = transfer.Destination,
            ConflictAction = transfer.Conflict switch
            {
                PluginFileConflict.Skip => "skip",
                PluginFileConflict.Replace => "replace",
                PluginFileConflict.KeepBoth => "keep-both",
                _ => "error",
            },
            OperationId = $"remote-pane-{Guid.NewGuid():N}",
            FinishedFiles = new(_receipts, StringComparer.Ordinal),
        };
        RemoteTransferOutcome result;
        try
        {
            result = await _backend.TransferAsync(request, new FileProgress(progress), null, ct).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            // A lost response must invalidate even a retry of an older
            // request. Only an explicit unfinished list can enable Retry.
            _previous = null;
            _unfinished = [];
            _receipts.Clear();
            if (failure is OperationCanceledException) throw;
            return new(0, 0, 1, false, false,
                RemoteTransferOutcome.ReviewMessage(transfer.Upload, transfer.Destination) + " " + failure.Message);
        }
        var uncertain = result.RequiresReview;
        _unfinished = uncertain ? [] : result.RetrySources;
        var completed = 0;
        var failed = 0;
        var skipped = 0;
        string? error = null;
        foreach (var item in result.Items)
        {
            if (item.Status == "completed")
            {
                if (item.IsDir) continue;
                completed++;
                if (_unfinished.Length != 0) _receipts[item.Source] = new(item.Destination, item.Bytes, item.Modified);
            }
            else if (item.Status == "skipped") skipped++;
            else if (item.Status != "cancelled")
            {
                failed++;
                error ??= item.Error ?? item.Source;
            }
        }
        if (_unfinished.Length == 0) { _receipts.Clear(); _previous = null; }
        else if (failed == 0 && !result.Cancelled) failed = _unfinished.Length;
        if (uncertain) return new(completed, skipped, Math.Max(1, failed), false, false,
            RemoteTransferOutcome.ReviewMessage(transfer.Upload, transfer.Destination));
        return new(completed, skipped, failed, result.Cancelled, _unfinished.Length != 0, error);
    }

    private sealed class FileProgress(IProgress<PluginFileProgress> progress) : IProgress<RemoteTransferProgress>
    {
        public void Report(RemoteTransferProgress update) =>
            progress.Report(new(update.Current, update.Total, update.CurrentFiles, update.CurrentItem)
            {
                Transferred = update.Transferred,
            });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _initial = null;
        _receipts.Clear();
        _previous = null;
        _unfinished = [];
        await _backend.DisconnectAsync(_sessionId, CancellationToken.None).ConfigureAwait(false);
    }
}
