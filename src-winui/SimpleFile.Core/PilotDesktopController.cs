using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed record PilotFile(string Name, string Revision, long Bytes)
{
    public override string ToString() => $"{Name}   ·   {TransferProgressFormatter.FormatBytes((ulong)Bytes)}";
}

internal sealed record PilotFolder(string Path, PilotFile[] Files, bool Available, bool Limited);
internal sealed record PilotVerifiedMove(PilotFile File, string Source, string Destination, string Epoch);
internal sealed record PilotMoveReview(PilotVerifiedMove Selection, TransferParents Parents);

internal sealed record PilotCopy(Guid Id, string Epoch, string Name, string Status, LocalCopyProgress? Progress,
    LocalCopyPause? Pause, bool Active, bool CanControl, bool UndoEligible,
    LocalCopyHistory? History = null, bool RedoEligible = false, bool Move = false, bool Replace = false,
    bool VerifiedMove = false, bool RequiresReview = false)
{
    // Mirrors MAX_PAUSE_TRANSITIONS in the engine catalog. Cancellation has its own command.
    private const long MaxPauseTransitions = 64;
    internal bool AwaitingReceipt { get; init; }
    internal bool CanPauseOrResume => CanControl && Pause is { Active: true, Version: >= 0 and < MaxPauseTransitions };

    public override string ToString() => $"{Name}   ·   {Status}";
}

internal sealed record PilotDesktopState(PilotFolder Input, PilotFolder Output, PilotCopy[] Copies,
    bool SafeMode, bool FromBackup, bool Frozen, bool Submitting, bool LostReply, int EngineId,
    string? CapacityBlock = null, string? VerifiedMoveDrive = null, string? Epoch = null, long AdmissionVersion = 0,
    HistoryPosition? HistoryPage = null)
{
    private bool CanQueue(PilotFile item) => !SafeMode && !Frozen && !Submitting && CapacityBlock is null
        && Input.Available && Input.Files.Contains(item) && !LocalCopyScope.IsPrivateFile(item.Name)
        && !Copies.Any(c => (c.Active || c.History?.State == "needsReview")
            && string.Equals(c.Name, item.Name, StringComparison.OrdinalIgnoreCase));

    internal bool CanStart(PilotFile? item) => item is not null && CanQueue(item) && Output.Available
        && !Output.Files.Any(f => string.Equals(item.Name, f.Name, StringComparison.OrdinalIgnoreCase));

    // Button eligibility uses only the selected listing. Inspect the drive
    // on explicit review, then require the same folders at confirmation.
    internal PilotVerifiedMove? ReviewVerifiedMove(PilotFile? file)
    {
        if (VerifiedMoveDrive is not { Length: 1 } drive || !char.IsAsciiLetterUpper(drive[0]) ||
            string.IsNullOrEmpty(Epoch) || file is null || !CanQueue(file) || !SyncPaths.ValidPart(file.Name) ||
            file.Name.TrimEnd() != file.Name || char.ToUpperInvariant(Output.Path[0]) == drive[0] && !CanStart(file))
            return null;
        return new(file, Path.Combine(Input.Path, file.Name), Path.Combine(drive + Output.Path[1..], file.Name), Epoch);
    }
}

// The window serializes these calls on a worker thread. A submit can remain in
// flight while independent status and control requests use the same client.
internal sealed partial class PilotDesktopController(string root, string profile, bool safeMode, bool offline = false,
    PilotSession? attached = null) : IAsyncDisposable
{
    private readonly bool _background = BackgroundTransfers.IsProfile(profile);
    private readonly List<Guid> _recent = [];
    private LocalCopyHistoryPage? _history;
    private Guid[] _active = [];
    private readonly Dictionary<Guid, LocalCopyMonitor> _monitors = [];
    private readonly Dictionary<Guid, string> _names = [];
    private PilotWorkspaceCheckpoint? _workspace;
    private PilotSession? _session = attached;
    private readonly bool _externallyAttached = attached is not null;
    internal bool Connected => _session?.Client.IsConnected == true;
    private PilotDesktopState? _state;
    private Task<bool>? _submission;
    internal bool HasPendingReply => _submission is not null;
    private long _water = -1;
    private int _historyProbe;

    internal static PilotFolder ListFolder(string profile, bool input, CancellationToken ct)
    {
        LocalCopyPilot.RequireProfile(profile);
        var path = Path.Combine(Path.GetDirectoryName(profile)!, input ? "input" : "output");
        try
        {
            using var folder = FileRevision.HoldFolder(path, FileRevision.Read(path));
            var files = new List<PilotFile>();
            var visited = 0;
            foreach (var file in new DirectoryInfo(path).EnumerateFiles())
            {
                ct.ThrowIfCancellationRequested();
                if (++visited > 256) break;
                if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device
                    | FileAttributes.Directory | FileAttributes.System | FileAttributes.Hidden)) != 0
                    || !SyncPaths.ValidPart(file.Name) || SyncPaths.Leftover(file.Name)
                    || LocalCopyScope.IsPrivateFile(file.Name)) continue;
                var revision = FileRevision.Read(file.FullName);
                if (revision.Length > 0) files.Add(new(file.Name, revision, file.Length));
            }
            return new(path, files.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToArray(), true, visited > 256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(path, [], false, false);
        }
    }

    internal async Task<PilotDesktopState> RefreshAsync(bool refreshFolders, CancellationToken ct, Guid? selected = null)
    {
        // Browse the two fixed local folders even if discovery or the engine
        // failed. Do not load, repair or acknowledge any checkpoint in this mode.
        if (offline)
        {
            if (!refreshFolders && _state is not null) return _state;
            return _state = new(ListFolder(profile, true, ct), ListFolder(profile, false, ct), [],
                SafeMode: true, FromBackup: false, Frozen: true, Submitting: false, LostReply: false, EngineId: 0);
        }
        if (_workspace is null)
        {
            _workspace = _background ? new(null, [], false) : PilotWorkspaceCheckpoint.Load(profile);
            _recent.AddRange(_workspace.OperationIds);
        }
        if (_session is null || !_session.Client.IsConnected)
        {
            // Only the owner of an attached session can rebind the process
            // handles and authorize a change of engine epoch.
            if (_externallyAttached) throw IpcException.Transport("The monitored engine disconnected.");
            if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
            _session = await PilotRuntime.ConnectAsync(root, profile, ct).ConfigureAwait(false);
            _monitors.Clear();
            _history = null;
            _water = -1;
        }

        var client = _session.Client;
        var admission = await client.GetLocalCopyAdmissionAsync(ct).ConfigureAwait(false);
        var scan = await LocalCopyScan.StartAsync(client, 64, ct).ConfigureAwait(false);
        var page = scan.First;
        if (page.Epoch != _session.Epoch || admission.Epoch != page.Epoch || page.HighWater < _water)
            throw new InvalidDataException("The engine session changed.");
        var changed = page.HighWater != _water;
        if (changed)
        {
            _active = await scan.ActiveAsync(ct).ConfigureAwait(false);
            if (!safeMode)
                await LocalCopyReplay.CatchUpAsync(scan, profile, ct).ConfigureAwait(false);
            if (_background && !safeMode)
            {
                if (page.HighWater > 0 && _history?.Position.Pinned != true)
                    _history = LocalCopyHistoryPage.Latest(profile, page.Epoch, page.HighWater, ct);
            }
            else
            {
                // A safe monitor must work without a writable projection.
                foreach (var id in await scan.RecentOperationsAsync(_water, HistoryLimit, ct).ConfigureAwait(false))
                    Remember(id);
            }
        }

        var reviews = _background ? await ReadReviewsAsync(client, page.Epoch, ct).ConfigureAwait(false) : [];
        var lostReply = false;
        if (_submission is { IsCompleted: true } completed)
        {
            lostReply = !await completed.ConfigureAwait(false);
            _submission = null;
        }
        // A new receipt doesn't invalidate earlier acknowledged receipts.
        // Check the selected entry and one rotating entry for history or
        // filesystem changes. A manual refresh checks every visible row.
        var displayed = _history?.Operations ?? _recent;
        var probe = displayed.Count == 0 ? Guid.Empty : displayed[_historyProbe % displayed.Count];
        // Walk against the insertion direction so one arrival per poll
        // cannot keep the probe on the same operation.
        _historyProbe = _historyProbe == 0 ? HistoryLimit - 1 : _historyProbe - 1;
        var refreshAll = refreshFolders || (!_background && changed);
        var historyChanged = false;
        var copies = new List<PilotCopy>();
        // Unresolved rows have their own limits. Newer completions cannot
        // evict a paused job, and reviews cannot consume all the Undo rows.
        var visible = _active.Concat(reviews).Concat(displayed).Distinct().ToArray();
        foreach (var old in _monitors.Keys.Except(visible).ToArray()) _monitors.Remove(old);
        foreach (var id in visible)
        {
            if (!_monitors.TryGetValue(id, out var monitor)) _monitors.Add(id, monitor = new(id));
            var previous = _state?.Copies.FirstOrDefault(c => c.Id == id);
            if (!refreshAll && id != selected && id != probe && previous is { Active: false }
                && monitor.Snapshot is { Receipt: not null, Acknowledged: true }
                && previous.RequiresReview == reviews.Contains(id))
            {
                copies.Add(previous);
                continue;
            }
            var copy = await ReadCopyAsync(_session, id, monitor, previous?.History, reviews, ct).ConfigureAwait(false);
            historyChanged |= copy.History is not null && previous?.History != copy.History;
            copies.Add(copy);
        }
        _water = page.HighWater;
        if (_state is null || refreshFolders || changed || historyChanged || lostReply)
        {
            var input = _background ? new("", [], false, false) : ListFolder(profile, true, ct);
            var output = _background ? input : ListFolder(profile, false, ct);
            _state = new(input, output, [], safeMode, _workspace.FromBackup, false, false, false, _session.EngineId);
        }
        return _state = _state with { Copies = [.. copies], Frozen = admission.Frozen, CapacityBlock = admission.CapacityBlock,
            VerifiedMoveDrive = safeMode || _background ? null : LocalCopyPilot.EnabledVerifiedDrive(profile), Epoch = _session.Epoch,
            Submitting = _submission is not null, LostReply = lostReply, AdmissionVersion = admission.Version,
            HistoryPage = _history?.Position };
    }

    private async Task<PilotCopy> ReadCopyAsync(PilotSession session, Guid id, LocalCopyMonitor monitor,
        LocalCopyHistory? prior, HashSet<Guid> reviews, CancellationToken ct)
    {
        var client = session.Client;
        if (monitor.Snapshot is not { Receipt: not null, Acknowledged: true })
            await monitor.RefreshAsync(client, profile, ct).ConfigureAwait(false);
        var snapshot = monitor.Snapshot!;
        if (snapshot.Epoch != session.Epoch) throw new InvalidDataException("Stale copy snapshot.");
        var transfer = LocalCopyPilot.ReadTransfer(profile, id, ct);
        var move = transfer.Move;
        var replace = transfer.Replace;
        LocalCopyPause? pause = null;
        if (snapshot.State == "accepted" && !transfer.Folder && (!move || transfer.VerifiedMove))
            pause = await client.GetLocalCopyPauseAsync(snapshot.Epoch, snapshot.OperationId, ct).ConfigureAwait(false);
        var name = (_background || move || replace || transfer.Folder) && snapshot.Receipt is null
            ? Path.GetFileName(transfer.Source)
            : _names.GetValueOrDefault(id);
        var copy = transfer.Folder
            ? PresentFolder(id, snapshot, name)
            : Present(id, snapshot, name, monitor.Progress, pause, safeMode, false, move, replace, transfer.VerifiedMove);
        // A worker may have exited after publication but before the final
        // database commit. No sample alone proves either success or failure.
        if (_background && copy.Active && monitor.Progress is null && pause is not { Active: true })
            return copy with { AwaitingReceipt = true, Status = "Waiting for a receipt" };
        if (snapshot.Receipt is { } result && (transfer.Folder || replace || transfer.VerifiedMove || LocalCopyScope.RequiresParents(profile, result)))
        {
            var workspace = Path.GetDirectoryName(profile)!;
            copy = copy with
            {
                Name = _background ? $"{result.Source} → {result.Destination}" :
                    $"{Path.GetRelativePath(workspace, result.Source)} → {Path.GetRelativePath(workspace, result.Destination)}",
            };
        }
        if (snapshot is { Acknowledged: true, Receipt: { UndoEligible: true } receipt })
        {
            var history = await client.GetLocalCopyHistoryAsync(snapshot.Epoch, snapshot.OperationId, ct)
                .ConfigureAwait(false);
            ValidateHistory(snapshot, history);
            if (prior is not null && prior.Epoch == history.Epoch &&
                (prior.Version > history.Version || prior.Version == history.Version && prior != history
                    && !(prior.State == "needsReview" && prior.CommandId == history.CommandId)))
                throw new InvalidDataException("Inconsistent history response.");
            var eligible = !safeMode && CanChangeHistory(id, receipt, history, move, replace, ct);
            copy = copy with
            {
                History = history,
                Status = history.State switch
                {
                    "undone" => move ? "Move undone" : replace ? "Replacement undone" : "Undone",
                    "restored" => move ? "Move redone" : replace ? "Replacement redone" : "Restored",
                    "needsReview" => "History needs review",
                    _ => copy.Status,
                },
                UndoEligible = eligible && history.State != "undone",
                RedoEligible = eligible && history.State == "undone",
            };
        }
        var pending = reviews.Contains(id);
        if (_background && !pending && reviews.Count < HistoryLimit &&
            (snapshot.State == "needsReview" || copy.History?.State == "needsReview"))
            copy = copy with { Status = "Interrupted · review recorded" };
        return copy with { RequiresReview = pending };
    }

    internal Task BrowseHistoryAsync(HistoryPosition expected, HistoryDirection direction, CancellationToken ct)
    {
        if (_history is null || _history.Position != expected || expected.Epoch != _session?.Epoch || !Connected)
            throw new InvalidOperationException("Refresh before browsing transfer history.");
        _history = _history.Navigate(profile, direction, _water, ct);
        return Task.CompletedTask;
    }

    private const int HistoryLimit = LocalCopyHistoryPage.Size;

    private void Remember(Guid id)
    {
        _recent.Remove(id);
        _recent.Insert(0, id);
        if (_recent.Count <= HistoryLimit) return;
        var old = _recent[^1];
        _names.Remove(old);
        _recent.RemoveAt(HistoryLimit);
    }

    internal Task StartAsync(PilotFile file, CancellationToken ct) => StartAsync(file, null, ct);

    internal PilotMoveReview PrepareVerifiedMove(PilotVerifiedMove selection)
    {
        if (safeMode || _state is null || _state.ReviewVerifiedMove(selection.File) != selection ||
            LocalCopyPilot.EnabledVerifiedDrive(profile) != _state.VerifiedMoveDrive)
            throw new InvalidOperationException("Choose an available verified move.");
        using var registration = PilotInstallation.Enter(profile, minimum: PilotSelection.VerifiedMoves);
        using var parents = LocalCopyScope.HoldVerifiedMove(profile, selection.Source, selection.Destination);
        return new(selection, TransferParents.Read(selection.Source, selection.Destination));
    }

    internal Task StartVerifiedMoveAsync(PilotMoveReview review, CancellationToken ct) =>
        StartAsync(review.Selection.File, review, ct);

    private async Task StartAsync(PilotFile file, PilotMoveReview? confirmation, CancellationToken ct)
    {
        var review = confirmation?.Selection;
        if (safeMode || _session is null || _state is null || _submission is not null ||
            (review is null ? !_state.CanStart(file) : _state.ReviewVerifiedMove(file) != review))
            throw new InvalidOperationException("Choose an available input file.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var admission = await _session.Client.GetLocalCopyAdmissionAsync(deadline.Token).ConfigureAwait(false);
        if (admission.Epoch != _session.Epoch || admission.Frozen || admission.CapacityBlock is not null)
            throw new InvalidOperationException("The engine is not accepting new transfers.");
        if (review is not null && (review.Epoch != admission.Epoch ||
            LocalCopyPilot.EnabledVerifiedDrive(profile) != _state.VerifiedMoveDrive))
            throw new InvalidOperationException("Review the verified move again.");
        ct.ThrowIfCancellationRequested();
        var id = confirmation is null ? Reserve(profile, file)
            : LocalCopyPilot.ReserveVerifiedMove(profile, confirmation.Selection.Source, confirmation.Selection.Destination,
                file.Revision, confirmation.Parents);
        Remember(id);
        _names[id] = file.Name;
        var layout = _workspace?.Layout ?? new WorkspaceLayout
        {
            DualPaneEnabled = true, Primary = new() { Path = _state.Input.Path },
            Secondary = new() { Path = _state.Output.Path },
        };
        // Persist before the only submit. A lost reply is reconciled by reads.
        PilotWorkspaceCheckpoint.Save(profile, layout, _recent);
        ct.ThrowIfCancellationRequested();
        _submission = SubmitOnceAsync(_session.Client, id, review?.Epoch, ct);
    }

    internal static Guid Reserve(string profile, PilotFile file)
    {
        LocalCopyPilot.RequireProfile(profile);
        if (!SyncPaths.ValidPart(file.Name) || LocalCopyScope.IsPrivateFile(file.Name))
            throw new InvalidDataException("Invalid file name.");
        var folder = Path.GetDirectoryName(profile)!;
        var input = Path.Combine(folder, "input");
        var output = Path.Combine(folder, "output");
        using var from = FileRevision.HoldFolder(input, FileRevision.Read(input));
        using var to = FileRevision.HoldFolder(output, FileRevision.Read(output));
        var source = Path.Combine(input, file.Name);
        using var pin = FileRevision.OpenOrdinaryFile(source);
        FileRevision.Require(source, file.Revision);
        return LocalCopyPilot.ReserveShared(profile, source, Path.Combine(output, file.Name));
    }

    private async Task<bool> SubmitOnceAsync(NamedPipeJsonClient client, Guid id, string? moveEpoch, CancellationToken ct,
        Action<LocalCopyPilot.Intent>? validate = null)
    {
        try
        {
            if (moveEpoch is null) await LocalCopyPilot.SubmitAsync(client, profile, id, ct, validate).ConfigureAwait(false);
            else await LocalCopyPilot.SubmitMoveAsync(client, profile, id, moveEpoch, ct, validate).ConfigureAwait(false);
            return true;
        }
        catch (Exception) { return false; } // The engine snapshot owns the outcome, including after disconnect.
    }

    internal static void ValidateHistory(LocalCopySnapshot snapshot, LocalCopyHistory history)
    {
        static bool SamePublication(LocalCopyReceipt receipt, string? current)
        {
            var original = receipt.Revision;
            // Six hex fields, at most 128 bits apiece, plus separators.
            if (original is null || current is null || current.Length > 6 * 32 + 5) return false;
            if (receipt.Reason == "verifiedMove") return LocalCopyPilot.SameMovedFile(original, current);
            int end = original.LastIndexOf('.');
            var fields = current.Split('.');
            return fields.Length == 6 && fields.All(f => f.Length is > 0 and <= 32 && f.All(char.IsAsciiHexDigit))
                && end == current.LastIndexOf('.')
                && original.AsSpan(0, end).SequenceEqual(current.AsSpan(0, end));
        }

        if (history is null || history.Epoch != snapshot.Epoch || history.OperationId != snapshot.OperationId
            || snapshot is not { Acknowledged: true, Receipt.UndoEligible: true }
            || history.Version is < 0 or > 64
            || (history.Version == 0 ? history.CommandId is not null :
                !Guid.TryParseExact(history.CommandId, "N", out var id) || id == Guid.Empty
                || id.ToString("N") != history.CommandId || history.CommandId == history.OperationId)
            || !(history.State switch
            {
                "copied" or "moved" => history.Version == 0 && history.Revision == snapshot.Receipt.Revision &&
                    (history.State == "moved") == (snapshot.Receipt.Reason is "moved" or "verifiedMove"),
                "undone" => history.Version % 2 == 1 && SamePublication(snapshot.Receipt, history.Revision),
                "restored" => history.Version > 0 && history.Version % 2 == 0 && SamePublication(snapshot.Receipt, history.Revision),
                "needsReview" => history.Version > 0 && history.Revision is null,
                _ => false,
            }))
            throw new InvalidDataException("The history does not match the selected transfer.");
    }

    private bool CanChangeHistory(Guid id, LocalCopyReceipt receipt, LocalCopyHistory history, bool move, bool replace,
        CancellationToken ct)
    {
        if (history.Version >= 64 || history.Revision is null) return false;
        try
        {
            if (!LocalCopyPilot.HasProjectedCopy(profile, id, receipt, ct)) return false;
            if (receipt.Reason == "verifiedMove")
                return LocalCopyPilot.CanChangeVerifiedMove(profile, id, receipt, history, ct);
            var guarded = move || replace || LocalCopyScope.RequiresParents(profile, receipt);
            using var parents = guarded ? LocalCopyScope.Hold(profile, Path.GetDirectoryName(receipt.Source)!,
                Path.GetDirectoryName(receipt.Destination)!) : null;
            if (guarded) LocalCopyPilot.CheckHistoryParents(profile, id, ct);
            if (!move && !replace && FileRevision.Read(receipt.Source) != receipt.SourceRevision) return false;
            // Undo a move to its vacant original name. Redo requires the
            // same verified file there and a still vacant output name.
            var kept = move ? receipt.Source :
                LocalCopyScope.RetainedPath(profile, id, receipt.Destination, LocalCopyScope.Retained.Copy);
            var redo = history.State == "undone";
            using var owned = FileRevision.OpenOrdinaryFile(redo ? kept : receipt.Destination);
            if (FileRevision.ViewerVersion(owned) != history.Revision ||
                !FileRevision.IsPlainInventoryFile(owned.SafeFileHandle)) return false;
            var vacant = redo ? receipt.Destination : kept;
            if (replace)
            {
                // A replacement has two owned files. Redo parks the verified
                // original again before putting the new file back in Output.
                var original = LocalCopyPilot.PublishedOriginal(profile, id, history, ct);
                if (original is null) return false;
                var retained = LocalCopyScope.RetainedPath(profile, id, receipt.Destination, LocalCopyScope.Retained.Replaced);
                using var previous = FileRevision.OpenOrdinaryFile(redo ? receipt.Destination : retained);
                using var source = FileRevision.OpenOrdinaryFile(receipt.Source);
                if (FileRevision.ViewerVersion(previous) != original || !FileRevision.IsPlainInventoryFile(previous.SafeFileHandle)
                    || FileRevision.ViewerVersion(source) != receipt.SourceRevision || !FileRevision.IsPlainInventoryFile(source.SafeFileHandle)
                    || !LocalCopyScope.ExactPair(source, redo ? previous : owned, receipt.Source)) return false;
                if (redo) vacant = retained;
            }
            // Do not overwrite a file occupying the expected vacancy.
            try { _ = File.GetAttributes(vacant); return false; }
            catch (FileNotFoundException) { return true; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }

    internal async Task ChangeHistoryAsync(PilotCopy copy, CancellationToken ct)
    {
        if (safeMode || _session is null || _session.Epoch != copy.Epoch || _state is not { Frozen: false }
            || _state.Copies.FirstOrDefault(c => c.Id == copy.Id) != copy
            || copy.History is not { } current || !(copy.UndoEligible || copy.RedoEligible)
            || !_monitors.TryGetValue(copy.Id, out var monitor) || monitor.Snapshot is not { Receipt: { } receipt } snapshot
            || !CanChangeHistory(copy.Id, receipt, current, copy.Move, copy.Replace, ct))
            throw new InvalidOperationException("Refresh before changing this transfer.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var command = Guid.NewGuid().ToString("N");
        var result = await _session.Client.ApplyLocalCopyHistoryAsync(copy.Epoch, receipt.OperationId, command,
            current.Version, copy.RedoEligible ? "redo" : "undo", receipt.ReceiptId, receipt.IntentDigest, deadline.Token)
            .ConfigureAwait(false);
        ValidateHistory(snapshot, result);
        if (result.CommandId != command || result.Version != current.Version + 1 || result.State == "needsReview")
            throw new InvalidDataException("The history action was not confirmed.");
    }

    internal async Task ControlAsync(PilotCopy copy, bool? pause, CancellationToken ct)
    {
        if (safeMode || !copy.CanControl || _session is null || _session.Epoch != copy.Epoch
            || _state?.Copies.FirstOrDefault(c => c.Id == copy.Id) is not { CanControl: true } current
            || current.Epoch != copy.Epoch)
            throw new InvalidOperationException("This control needs a current, active copy.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var operation = copy.Id.ToString("N");
        var command = Guid.NewGuid().ToString("N");
        if (pause.HasValue)
        {
            if (!current.CanPauseOrResume)
                throw new InvalidOperationException("This copy has reached its pause limit.");
            if (copy.Pause is not { Active: true } control || pause.Value == control.Requested
                || current.Pause?.Version != control.Version)
                throw new InvalidOperationException("Refresh the pause state.");
            await _session.Client.SetLocalCopyPauseAsync(copy.Epoch, operation, command, control.Version,
                pause.Value, deadline.Token).ConfigureAwait(false);
        }
        else if (!await _session.Client.CancelLocalCopyAsync(copy.Epoch, operation, command, 1, deadline.Token).ConfigureAwait(false))
            throw new InvalidOperationException("The cancellation window has closed.");
    }

    private static PilotCopy PresentFolder(Guid id, LocalCopySnapshot snapshot, string? name)
    {
        LocalCopyPilot.ValidateSnapshot(id, snapshot, null);
        var status = snapshot.State switch
        {
            "completed" when snapshot.Receipt is { Reason: "folderCreated", UndoEligible: false } => "Folder created",
            "failed" => "Folder creation blocked",
            "accepted" => "Creating folder",
            "proposed" => "Folder not accepted",
            _ => "Folder needs review",
        };
        return new(id, snapshot.Epoch, name ?? "Folder", status, null, null, snapshot.State == "accepted", false, false);
    }

    internal static PilotCopy Present(Guid id, LocalCopySnapshot snapshot, string? name, LocalCopyProgress? progress,
        LocalCopyPause? pause, bool safeMode, bool eligible, bool move = false, bool replace = false, bool verifiedMove = false)
    {
        LocalCopyPilot.ValidateSnapshot(id, snapshot, null);
        if (snapshot.Receipt is { } receipt) LocalCopyPilot.ValidateReceiptShape(id, receipt);
        verifiedMove |= snapshot.Receipt?.Reason == "verifiedMove";
        if (move && replace || verifiedMove && !move ||
            snapshot.State == "completed" && move != (snapshot.Receipt?.Reason is "moved" or "verifiedMove"))
            throw new InvalidDataException("The receipt does not match the transfer type.");
        if (pause is not null && (pause.Epoch != snapshot.Epoch || pause.OperationId != snapshot.OperationId
            || pause.Version < 0 || pause.Paused && !pause.Requested || pause.Requested && !pause.Active))
            throw new InvalidDataException("Stale pause status.");
        var active = snapshot.State == "accepted";
        var copying = active && (!move || verifiedMove);
        var status = snapshot.State switch
        {
            "completed" => move ? "Moved" : replace ? "Replaced" : "Copied",
            "needsReview" => move ? "Move needs review" : replace ? "Replacement needs review" : "Needs review",
            "failed" when snapshot.Receipt?.Reason == "cancelledBeforeStart" => "Cancelled",
            "failed" when replace => "Replacement blocked",
            "failed" => move ? "Move blocked · Destination already exists" : "Destination already exists",
            "proposed" => move ? "Move not accepted" : replace ? "Replacement not accepted" : "Not accepted",
            _ when copying && pause?.Paused == true => "Paused",
            _ when copying && pause?.Requested == true => "Pausing…",
            _ when move => "Moving",
            _ when replace => "Replacing",
            _ => "Copying",
        };
        var title = snapshot.Receipt is { } result ? Path.GetFileName(result.Source) : name;
        return new(id, snapshot.Epoch, title ?? $"{(move ? "Move" : "Copy")} {id.ToString("N")[..8]}", status,
            copying ? progress : null, copying ? pause : null,
            active, copying && pause?.Active == true && !safeMode,
            eligible && !safeMode && snapshot.Receipt?.UndoEligible == true, Move: move, Replace: replace, VerifiedMove: verifiedMove);
    }

    // Ordinary window close only detaches this pipe. Never call Shutdown or Cancel here.
    public ValueTask DisposeAsync() => _session?.DisposeAsync() ?? ValueTask.CompletedTask;
}
