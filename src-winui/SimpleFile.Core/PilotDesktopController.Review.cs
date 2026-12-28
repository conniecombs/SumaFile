using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed partial class PilotDesktopController
{
    // Only the local standalone background profile has this manual recovery
    // command. Never thaw an enrolled updater or another supervisor's stop.
    internal async Task ResumeAdmissionAsync(PilotDesktopState shown, CancellationToken ct)
    {
        if (!_background || safeMode || _session is null || !shown.Frozen || shown.Epoch != _session.Epoch
            || _state is null || _state.Epoch != shown.Epoch || _state.AdmissionVersion != shown.AdmissionVersion)
            throw new InvalidOperationException("Refresh before resuming background transfers.");
        using var lease = FileRevision.AcquirePilotTransitionLock(profile, "background-start.lock");
        var result = await _session.Client.SetLocalCopyAdmissionAsync(_session.Epoch, Guid.NewGuid().ToString("N"),
            shown.AdmissionVersion, false, ct).ConfigureAwait(false);
        if (result.Frozen || result.Epoch != _session.Epoch || result.Version != shown.AdmissionVersion + 1)
            throw new IOException("The engine did not confirm the change. Refresh to check the current state.");
    }

    internal async Task<Guid> ImportAsync(BackgroundQueue.Review review, string epoch, CancellationToken ct)
    {
        using var transition = FileRevision.AcquirePilotTransitionLock(profile, "background-start.lock");
        await RequireQueueChangeAsync(epoch, ct).ConfigureAwait(false);
        var id = BackgroundQueue.TransferOwnership(review, ct);
        Remember(id);
        _names[id] = review.Selection.Job.FirstSource;
        ct.ThrowIfCancellationRequested();
        // Do not wait for a long transfer on the dialog. Only the first explicit
        // command can submit. A reconnect obtains the receipt through replay.
        _submission = SubmitOnceAsync(_session!.Client, id, review.Selection.Job.Move ? epoch : null, ct,
            review.RequireProposal);
        return id;
    }

    internal async Task ReturnSavedTransferAsync(BackgroundQueue.Candidate job, string epoch, CancellationToken ct)
    {
        using var transition = FileRevision.AcquirePilotTransitionLock(profile, "background-start.lock");
        await RequireQueueChangeAsync(epoch, ct, returning: true).ConfigureAwait(false);
        var id = BackgroundQueue.ReturnUnaccepted(job, ct);
        _recent.Remove(id);
        _names.Remove(id);
        _monitors.Remove(id);
    }

    private async Task RequireQueueChangeAsync(string epoch, CancellationToken ct, bool returning = false)
    {
        if (!_background || safeMode || _session is null || _session.Epoch != epoch || _submission is not null
            || _state is not { Frozen: false } || !returning && _state.CapacityBlock is not null)
            throw new InvalidOperationException("Refresh and review the saved job again.");
        var admission = await _session.Client.GetLocalCopyAdmissionAsync(ct).ConfigureAwait(false);
        if (admission.Epoch != epoch || admission.Frozen || !returning && admission.CapacityBlock is not null)
            throw new InvalidOperationException("The engine is not accepting new transfers.");
    }

    // Reviews must not disappear when subsequent work fills the recent list.
    // Fetch independently of the receipt cursor because another window may
    // have resolved a review without changing the event stream.
    private async Task<HashSet<Guid>> ReadReviewsAsync(NamedPipeJsonClient client, string epoch, CancellationToken ct)
    {
        var operations = await client.GetLocalCopyReviewsAsync(epoch, ct).ConfigureAwait(false);
        if (operations.Length > HistoryLimit) throw new InvalidDataException("Invalid review list.");
        var reviews = new HashSet<Guid>();
        foreach (var operation in operations)
        {
            if (!Guid.TryParseExact(operation, "N", out var id) || id == Guid.Empty ||
                id.ToString("N") != operation || !reviews.Add(id))
                throw new InvalidDataException("Invalid review operation.");
        }
        return reviews;
    }

    // A poll is observation only. Explicit receipt lookup has authority
    // to settle an abandoned acceptance under its original exclusive lease.
    internal async Task CheckReceiptAsync(PilotCopy copy, CancellationToken ct)
    {
        if (!_background || safeMode || _session is null || _session.Epoch != copy.Epoch
            || _state is not { Frozen: false } || !copy.AwaitingReceipt || !copy.Active
            || _state.Copies.FirstOrDefault(c => c.Id == copy.Id) != copy
            || !_monitors.TryGetValue(copy.Id, out var monitor) || monitor.Progress is not null
            || monitor.Snapshot is not { State: "accepted", Receipt: null })
            throw new InvalidOperationException("Refresh before checking this receipt.");
        await LocalCopyPilot.GetReceiptAsync(_session.Client, profile, copy.Id, ct).ConfigureAwait(false);
    }

    internal async Task PreserveAsync(PilotCopy copy, CancellationToken ct)
    {
        if (!_background || safeMode || _session is null || _session.Epoch != copy.Epoch ||
            _state is not { Frozen: false } || !copy.RequiresReview || copy.Active ||
            _state.Copies.FirstOrDefault(c => c.Id == copy.Id) != copy ||
            !_monitors.TryGetValue(copy.Id, out var monitor) ||
            monitor.Snapshot is not { Acknowledged: true, Receipt: { } receipt })
            throw new InvalidOperationException("Refresh before reviewing this transfer.");
        var version = copy.History is { State: "needsReview" } history ? history.Version : 0;
        if (version == 0 && receipt.Status != "needsReview")
            throw new InvalidOperationException("The transfer no longer needs review.");
        if (!await _session.Client.PreserveLocalCopyReviewAsync(copy.Epoch, receipt.OperationId,
            Guid.NewGuid().ToString("N"), receipt.ReceiptId, receipt.IntentDigest, version, ct).ConfigureAwait(false))
            throw new IOException("The review was not confirmed.");
    }
}
