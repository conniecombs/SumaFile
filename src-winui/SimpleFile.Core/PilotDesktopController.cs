using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed record PilotFile(string Name, string Revision, long Bytes)
{
    public override string ToString() => $"{Name}   ·   {TransferProgressFormatter.FormatBytes((ulong)Bytes)}";
}

internal sealed record PilotFolder(string Path, PilotFile[] Files, bool Available, bool Limited);

internal sealed record PilotCopy(Guid Id, string Epoch, string Name, string Status, LocalCopyProgress? Progress,
    LocalCopyPause? Pause, bool Active, bool CanControl, bool UndoEligible)
{
    // Mirrors MAX_PAUSE_TRANSITIONS in the engine catalog. Cancellation has its own command.
    private const long MaxPauseTransitions = 64;
    internal bool CanPauseOrResume => CanControl && Pause is { Active: true, Version: >= 0 and < MaxPauseTransitions };

    public override string ToString() => $"{Name}   ·   {Status}";
}

internal sealed record PilotDesktopState(PilotFolder Input, PilotFolder Output, PilotCopy[] Copies,
    bool SafeMode, bool FromBackup, bool Frozen, bool Submitting, bool LostReply, int EngineId)
{
    internal bool CanStart(PilotFile? item) => item is not null && !SafeMode && !Frozen && !Submitting
        && Input.Available && Output.Available && Input.Files.Contains(item)
        && !Output.Files.Any(f => string.Equals(item.Name, f.Name, StringComparison.OrdinalIgnoreCase))
        && !Copies.Any(c => c.Active && string.Equals(c.Name, item.Name, StringComparison.OrdinalIgnoreCase));
}

// The window serializes these calls on a worker thread. A submit can remain in
// flight while independent status and control requests use the same client.
internal sealed class PilotDesktopController(string root, string profile, bool safeMode, bool offline = false) : IAsyncDisposable
{
    private readonly List<Guid> _recent = [];
    private readonly Dictionary<Guid, LocalCopyMonitor> _monitors = [];
    private readonly Dictionary<Guid, string> _names = [];
    private PilotWorkspaceCheckpoint? _workspace;
    private PilotSession? _session;
    private PilotDesktopState? _state;
    private Task<bool>? _submission;
    private long _water = -1;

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
                    || !SyncPaths.ValidPart(file.Name) || SyncPaths.Leftover(file.Name)) continue;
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

    internal async Task<PilotDesktopState> RefreshAsync(bool refreshFolders, CancellationToken ct)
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
            _workspace = PilotWorkspaceCheckpoint.Load(profile);
            _recent.AddRange(_workspace.OperationIds);
        }
        if (_session is null || !_session.Client.IsConnected)
        {
            if (_session is not null) await _session.DisposeAsync().ConfigureAwait(false);
            _session = await PilotRuntime.ConnectAsync(root, profile, ct).ConfigureAwait(false);
            _monitors.Clear();
            _water = -1;
        }

        var client = _session.Client;
        var admission = await client.GetLocalCopyAdmissionAsync(ct).ConfigureAwait(false);
        var page = await client.GetLocalCopyPageAsync("", 0, 0, 64, ct).ConfigureAwait(false);
        LocalCopyReplay.ValidatePage(page, "", 0, 0, 64);
        if (page.Epoch != _session.Epoch || admission.Epoch != page.Epoch || page.HighWater < _water)
            throw new InvalidDataException("The engine session changed.");
        var changed = page.HighWater != _water;
        if (changed)
        {
            // Discover recent operations even if the client died before recording
            // its view or another window started a copy. Never submit a restored ID.
            if (page.HasMore)
            {
                var after = page.HighWater - 64;
                page = await client.GetLocalCopyPageAsync(page.Epoch, after, page.HighWater, 64, ct).ConfigureAwait(false);
                LocalCopyReplay.ValidatePage(page, _session.Epoch, after, after + 64, 64);
            }
            if (!safeMode)
                await LocalCopyReplay.CatchUpAsync(client, profile, 64, ct).ConfigureAwait(false);
            foreach (var entry in page.Entries) Remember(Guid.ParseExact(entry.OperationId, "N"));
        }

        var lostReply = false;
        if (_submission is { IsCompleted: true } completed)
        {
            lostReply = !await completed.ConfigureAwait(false);
            _submission = null;
        }
        var copies = new List<PilotCopy>();
        foreach (var id in _recent)
        {
            if (!_monitors.TryGetValue(id, out var monitor)) _monitors.Add(id, monitor = new(id));
            if (monitor.Snapshot?.Receipt is not null && !changed && !refreshFolders &&
                _state?.Copies.FirstOrDefault(c => c.Id == id) is { Active: false } previous)
            {
                copies.Add(previous);
                continue;
            }
            if (monitor.Snapshot?.Receipt is null)
                await monitor.RefreshAsync(client, profile, ct).ConfigureAwait(false);
            var snapshot = monitor.Snapshot!;
            if (snapshot.Epoch != _session.Epoch) throw new InvalidDataException("Stale copy snapshot.");
            LocalCopyPause? pause = null;
            if (snapshot.State == "accepted")
                pause = await client.GetLocalCopyPauseAsync(snapshot.Epoch, snapshot.OperationId, ct).ConfigureAwait(false);
            var eligible = !safeMode && snapshot.Receipt is { UndoEligible: true } receipt
                && LocalCopyPilot.UndoCandidate(profile, id, receipt, ct) is not null;
            copies.Add(Present(id, snapshot, _names.GetValueOrDefault(id), monitor.Progress, pause, safeMode, eligible));
        }
        _water = page.HighWater;
        if (_state is null || refreshFolders || changed || lostReply)
        {
            var input = ListFolder(profile, true, ct);
            var output = ListFolder(profile, false, ct);
            _state = new(input, output, [], safeMode, _workspace.FromBackup, false, false, false, _session.EngineId);
        }
        return _state = _state with { Copies = [.. copies], Frozen = admission.Frozen,
            Submitting = _submission is not null, LostReply = lostReply };
    }

    private void Remember(Guid id)
    {
        _recent.Remove(id);
        _recent.Insert(0, id);
        if (_recent.Count <= 64) return;
        var old = _recent[^1];
        _monitors.Remove(old);
        _names.Remove(old);
        _recent.RemoveAt(64);
    }

    internal async Task StartAsync(PilotFile file, CancellationToken ct)
    {
        if (safeMode || _session is null || _state?.CanStart(file) != true || _submission is not null)
            throw new InvalidOperationException("Choose an available input file.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var admission = await _session.Client.GetLocalCopyAdmissionAsync(deadline.Token).ConfigureAwait(false);
        if (admission.Epoch != _session.Epoch || admission.Frozen)
            throw new InvalidOperationException("The engine is not accepting new copies.");
        var id = Reserve(profile, file);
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
        _submission = SubmitOnceAsync(_session.Client, id, ct);
    }

    internal static Guid Reserve(string profile, PilotFile file)
    {
        LocalCopyPilot.RequireProfile(profile);
        if (!SyncPaths.ValidPart(file.Name)) throw new InvalidDataException("Invalid file name.");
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

    private async Task<bool> SubmitOnceAsync(NamedPipeJsonClient client, Guid id, CancellationToken ct)
    {
        try { await LocalCopyPilot.SubmitAsync(client, profile, id, ct).ConfigureAwait(false); return true; }
        catch (Exception) { return false; } // The engine snapshot owns the outcome, including after disconnect.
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

    internal static PilotCopy Present(Guid id, LocalCopySnapshot snapshot, string? name, LocalCopyProgress? progress,
        LocalCopyPause? pause, bool safeMode, bool eligible)
    {
        LocalCopyPilot.ValidateSnapshot(id, snapshot, null);
        if (snapshot.Receipt is { } receipt) LocalCopyPilot.ValidateReceiptShape(id, receipt);
        if (pause is not null && (pause.Epoch != snapshot.Epoch || pause.OperationId != snapshot.OperationId
            || pause.Version < 0 || pause.Paused && !pause.Requested || pause.Requested && !pause.Active))
            throw new InvalidDataException("Stale pause status.");
        var active = snapshot.State == "accepted";
        var status = snapshot.State switch
        {
            "completed" => "Copied",
            "needsReview" => "Needs review",
            "failed" when snapshot.Receipt?.Reason == "cancelledBeforeStart" => "Cancelled",
            "failed" => "Destination already exists",
            "proposed" => "Not accepted",
            _ when pause?.Paused == true => "Paused",
            _ when pause?.Requested == true => "Pausing…",
            _ => "Copying",
        };
        var title = snapshot.Receipt is { } result ? Path.GetFileName(result.Source) : name;
        return new(id, snapshot.Epoch, title ?? $"Copy {id.ToString("N")[..8]}", status, active ? progress : null,
            active ? pause : null, active, active && pause?.Active == true && !safeMode,
            eligible && !safeMode && snapshot.Receipt?.UndoEligible == true);
    }

    // Ordinary window close only detaches this pipe. Never call Shutdown or Cancel here.
    public ValueTask DisposeAsync() => _session?.DisposeAsync() ?? ValueTask.CompletedTask;
}
