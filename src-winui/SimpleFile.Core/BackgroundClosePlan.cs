namespace SimpleFile.Core;

// A close prompt never operates on a group, a stale selection or a job
// discovered only after the user chose a different one.
internal readonly record struct BackgroundClosePlan(bool HasWork, PilotCopy? Transfer = null)
{
    internal bool CanPause => Transfer is { CanPauseOrResume: true, Pause.Requested: false };

    internal static BackgroundClosePlan Capture(PilotDesktopState shown, Guid[] active, bool submitting)
    {
        if (active.Length == 0) return new(submitting);
        if (shown.SafeMode || active.Length != 1) return new(true);
        var copy = shown.Copies.FirstOrDefault(row => row.Id == active[0]);
        return copy is { Active: true, CanControl: true, Pause.Active: true } && copy.Epoch == shown.Epoch
            ? new(true, copy) : new(true);
    }

    internal bool ConfirmedPause(PilotDesktopState? current) =>
        CanPause && current is { SafeMode: false } && current.Epoch == Transfer!.Epoch &&
        current.Copies.Where(c => c.Active).ToArray() is [var row] && row.Id == Transfer.Id &&
        row.Epoch == Transfer.Epoch && row.Pause is { Active: true, Paused: true, Requested: true } pause &&
        pause.Version == Transfer.Pause!.Version + 1;
}

internal sealed partial class PilotDesktopController
{
    // Inspect just the live IDs on this connection. Closing must not start a
    // replacement engine, project a receipt or submit an interrupted request.
    internal async Task<BackgroundClosePlan> InspectCloseAsync(CancellationToken ct)
    {
        if (!_background || _state is null || _session is null)
            throw new InvalidOperationException("Refresh the transfer monitor first.");
        var scan = await LocalCopyScan.StartAsync(_session.Client, 64, ct).ConfigureAwait(false);
        if (scan.First.Epoch != _session.Epoch || _state.Epoch != _session.Epoch || scan.First.HighWater < _water)
            throw new InvalidDataException("The transfer session changed.");
        var active = await scan.ActiveAsync(ct).ConfigureAwait(false);
        return BackgroundClosePlan.Capture(_state, active, _submission is { IsCompleted: false });
    }

    internal async Task ControlOnCloseAsync(BackgroundClosePlan plan, bool pause, CancellationToken ct)
    {
        if (plan.Transfer is not { } copy || pause && !plan.CanPause || _session is null ||
            (await InspectCloseAsync(ct).ConfigureAwait(false)).Transfer != copy)
            throw new InvalidOperationException("The active transfer changed. Check its status first.");
        var key = copy.Id.ToString("N");
        var client = _session.Client;
        var status = await client.GetLocalCopyPauseAsync(copy.Epoch, key, ct).ConfigureAwait(false);
        if (status != copy.Pause) throw new InvalidOperationException("The pause state changed. Check the transfer first.");
        await ControlAsync(copy, pause ? true : null, ct).ConfigureAwait(false);
        if (!pause) return;

        // SetPause acknowledges the command before the engine reaches a safe
        // checkpoint. Bound the wait and let the next refresh decide whether
        // closing is safe. Never retry the command if its reply was lost.
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var next = await client.GetLocalCopyPauseAsync(copy.Epoch, key, ct).ConfigureAwait(false);
            if (!next.Active || next.Paused || next.Version != status.Version + 1) break;
            await Task.Delay(100, ct).ConfigureAwait(false);
        }
    }
}
