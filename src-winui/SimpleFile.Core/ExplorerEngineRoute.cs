using SimpleFile.Ipc;

namespace SimpleFile.Core;

// This is a second client of the existing engine. It never launches a writer,
// thaws admission, owns an ordinary queue ticket or retries a submit.
internal sealed partial class ExplorerEngineRoute : IDisposable
{
    private readonly PilotGeneration _build;
    private readonly PilotExplorerParticipant _participant;
    private readonly string _profile;
    private readonly string _identity;
    private readonly string _epoch;
    private readonly int _engine;
    private readonly string _input;
    internal string Input => _input;
    internal string Output { get; }
    internal BackgroundBrowser? Browser { get; }
    internal WorkspaceLayout InitialLayout => new()
    {
        DualPaneEnabled = true, Primary = new() { Path = _input }, Secondary = new() { Path = Output },
    };

    internal ExplorerEngineRoute(string root, string profile, string? input = null, string? output = null)
    {
        _profile = profile;
        _identity = PilotEndpoint.Identity(profile);
        var workspace = Path.GetDirectoryName(profile)!;
        var background = BackgroundTransfers.IsProfile(profile);
        if (background)
        {
            BackgroundTransfers.RequireProfile(profile);
            if (input is null || output is null) throw new InvalidDataException("Choose two folders.");
            BackgroundTransfers.RequireSeparateFolders(input, output);
            using var folders = LocalCopyScope.Hold(profile, input, output);
        }
        else if (input is not null || output is not null)
            throw new InvalidDataException("The fixture uses its own folders.");
        _input = input ?? Path.Combine(workspace, "input");
        Output = output ?? Path.Combine(workspace, "output");
        _build = PilotGeneration.ForProfile(root, profile);
        try
        {
            if (background) Browser = new BackgroundBrowser(profile);
            RequireOwner();
            var record = PilotEndpoint.Read(profile, _build.Digest);
            if (record is not { Retired: false, Epoch.Length: > 0 })
                throw new IOException("Start the engine desktop before opening Explorer.");
            using var process = record.OpenEngine(root) ?? throw new IOException("The copy engine exited.");
            _epoch = record.Epoch;
            _engine = process.Id;
            _participant = PilotExplorerParticipant.Join(profile, _build, record);
        }
        catch { Browser?.Dispose(); _build.Dispose(); throw; }
    }

    private void RequireOwner()
    {
        if (PilotEndpoint.Identity(_profile) != _identity || Browser is null &&
            PilotUiLifetime.Status(_profile) is not { Running: true, SafeMode: false, ManualOnly: false })
            throw new IOException("The original copy workspace must be open and writable.");
    }

    internal IDisposable HoldFolder(string path)
    {
        if (!LocalCopyScope.IsFolder(Input, path) && !LocalCopyScope.IsFolder(Output, path))
            throw new InvalidOperationException("Choose a folder inside the engine workspace.");
        return LocalCopyScope.Hold(_profile, path);
    }

    private async Task<TransferOperationStatus> RunAsync(TransferOperationViewModel row, Selection selected,
        TransferTarget? chosen, CancellationToken ct)
    {
        var source = selected.Source;
        var folder = selected.Folder;
        var name = Path.GetFileName(selected.Target);
        var destination = selected.Target;
        Guid operation = default;
        var progress = new Progress<LocalCopyProgress>(sample =>
        {
            if (!row.IsTerminal && !row.EndedByReset)
                row.ApplyExternalProgress(sample.BytesTransferred, sample.TotalBytes,
                    $"{name} · Controls in the copy window", (ulong)sample.BytesTransferred);
        });
        row.ApplyExternalProgress(0, 0, "Connecting to the copy engine");
        try
        {
            // Keep the UI dispatcher free during handle checks, generation
            // pinning, proposal creation and durable receipt projection.
            var receipt = await Task.Run(async () =>
            {
                using var participant = _participant.Hold();
                RequireOwner();
                await using var session = await PilotRuntime.ConnectPinnedAsync(_build, _profile, ct);
                if (session.EngineId != _engine || session.Epoch != _epoch)
                    throw new IOException("The copy engine changed. Reopen Explorer.");
                using var parents = LocalCopyScope.Hold(_profile, Path.GetDirectoryName(source)!, folder);
                if (chosen is not null) await chosen.RequireCurrentAsync(ct);
                using var input = FileRevision.OpenOrdinaryFile(source);
                using var output = selected.ExistingRevision is null ? null : FileRevision.OpenOrdinaryFile(selected.Original);
                if (Inspect(input, source, folder, row.Move) != (selected with { Alternate = null, Replace = false }))
                    throw new IOException("The selected file or folder changed. Select it again.");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var admission = await session.Client.GetLocalCopyAdmissionAsync(timeout.Token);
                if (admission.Epoch != _epoch || admission.Frozen || admission.CapacityBlock is not null)
                    throw new IOException("The engine is not accepting new transfers. Check the copy window.");
                RequireOwner();
                ct.ThrowIfCancellationRequested();
                var skip = !selected.Replace && selected.Alternate is null && selected.ExistingRevision is { } reviewed
                    ? new LocalCopyPilot.SkipChoice(Guid.NewGuid().ToString("N"), selected.Revision, reviewed)
                    : null;
                operation = row.Move && selected.AcrossVolumes
                    ? LocalCopyPilot.ReserveVerifiedMove(_profile, source, destination, selected.Revision,
                        new(selected.From, selected.To))
                    : row.Move
                    ? LocalCopyPilot.ReserveMove(_profile, source, destination, selected.Revision)
                    : selected.Replace
                    ? LocalCopyPilot.ReserveReplace(_profile, source, destination, selected.Revision, selected.ExistingRevision!)
                    : selected.Alternate is not null
                    ? LocalCopyPilot.ReserveKeepBoth(_profile, source, destination, selected.Revision, selected.ExistingRevision!)
                    : LocalCopyPilot.ReserveShared(_profile, source, destination, skip);
                LocalCopyReceipt result;
                if (row.Move)
                {
                    // The engine needs DELETE access. Release the read pin only
                    // after binding the reviewed revision and keep both parents.
                    input.Dispose();
                    ct.ThrowIfCancellationRequested();
                    result = await LocalCopyPilot.SubmitMoveAsync(session.Client, _profile, operation, _epoch, ct);
                }
                else if (skip is not null)
                {
                    // Finish the already confirmed decision on detach. Never retry it as a copy.
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    result = await LocalCopyPilot.SkipReviewedAsync(session.Client, _profile, operation, _epoch,
                        skip, deadline.Token);
                }
                else
                {
                    // Replace needs delete access on the original. Keep its
                    // read pin through ticket creation, then let the service
                    // reopen and verify that exact revision before moving it.
                    if (selected.Replace) output!.Dispose();
                    ct.ThrowIfCancellationRequested();
                    result = await SubmitOnceAsync(session, operation, progress, selected.Replace, ct);
                }
                if (result.Source != source || result.SourceRevision != selected.Revision || result.Destination != destination)
                    throw new InvalidDataException("The engine returned a different transfer.");
                return result;
            }, ct);
            row.SetOperationId(receipt.OperationId);
            if (selected is { ExistingRevision: not null, Alternate: null, Replace: false }) return TransferOperationStatus.Skipped;
            return Outcome(row, receipt, selected.Replace);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && operation == Guid.Empty)
        {
            return TransferOperationStatus.Cancelled;
        }
        catch (Exception error)
        {
            if (operation == Guid.Empty) row.SetErrorMessage($"{(row.Move ? "Move" : "Copy")} not submitted. {error.Message}");
            else
            {
                row.SetOperationId(operation.ToString("N"));
                row.FinishWithErrors(ReviewMessage(row, operation.ToString("N"), selected.Replace), true, []);
            }
        }
        return TransferOperationStatus.Failed;
    }

    private async Task<LocalCopyReceipt> SubmitOnceAsync(PilotSession session, Guid id,
        IProgress<LocalCopyProgress> progress, bool replace, CancellationToken ct)
    {
        var monitor = new LocalCopyMonitor(id);
        var submit = replace
            ? LocalCopyPilot.SubmitReplaceAsync(session.Client, _profile, id, _epoch, ct)
            : LocalCopyPilot.SubmitAsync(session.Client, _profile, id, ct);
        while (await Task.WhenAny(submit, Task.Delay(400, ct)) != submit && !ct.IsCancellationRequested)
        {
            using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tick.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await monitor.RefreshAsync(session.Client, _profile, tick.Token);
                if (monitor.Progress is { } sample && sample.Epoch == session.Epoch) progress.Report(sample);
            }
            catch (Exception) { break; } // Losing progress never invalidates the authoritative reply.
        }
        return await submit;
    }

    private static string ReviewMessage(TransferOperationViewModel row, string id, bool replace) => replace
        ? $"Review replacement {id} in the copy window. Keep the profile and both folders together. Do not retry."
        : row.Move
        ? $"Check both locations and move {id} in the copy window before trying again."
        : $"Check copy {id} in the copy window before trying again.";

    private static TransferOperationStatus Outcome(TransferOperationViewModel row, LocalCopyReceipt receipt, bool replace)
    {
        if (receipt.Status == "completed" && row.Move == (receipt.Reason is "moved" or "verifiedMove"))
            return TransferOperationStatus.Completed;
        if (receipt.Reason == "cancelledBeforeStart") return TransferOperationStatus.Cancelled;
        if (receipt.Reason == "destinationExists") row.SetErrorMessage("The destination already exists. Nothing was replaced.");
        else row.FinishWithErrors(ReviewMessage(row, receipt.OperationId, replace), true, []);
        return TransferOperationStatus.Failed;
    }

    internal void Detach() => _detached.Cancel();

    public void Dispose()
    {
        Detach();
        Browser?.Dispose();
        _participant.Dispose();
    }
}
