using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed partial class ExplorerEngineRoute
{
    private readonly CancellationTokenSource _detached = new();
    private int _restoreStarted;

    private sealed record Observed(Guid Id, string Source, string Target, bool Move, bool Replace)
    {
        internal LocalCopyMonitor Monitor { get; } = new(Id);
        internal TaskCompletionSource<TransferOperationStatus> End { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TransferOperationViewModel Row { get; set; } = null!;
    }

    // Startup only. Walk a fixed prefix so we also find a long-running
    // acceptance older than the last page. No lease, replay cursor, projection
    // or ACK belongs to this observer. One connection serves all restored rows.
    internal async Task RestoreActiveAsync(TransferManagerViewModel manager, CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _restoreStarted, 1) != 0) return;
        using var hold = _participant.Hold();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, _detached.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var session = await Task.Run(() => PilotRuntime.ConnectAsync(_build.Root, _profile, token), token);
        try
        {
            if (session.EngineId != _engine || session.Epoch != _epoch)
                throw new IOException("The engine changed. Reopen Explorer.");
            var active = await Task.Run(() => DiscoverAsync(session.Client, token), token);
            token.ThrowIfCancellationRequested();
            if (active.Count == 0) return;
            foreach (var item in active)
                item.Row = manager.ObserveEngineCopy(item.Id.ToString("N"), item.Source, item.Target, item.End.Task, item.Move);
            _ = FollowAsync(session, active);
            session = null;
        }
        finally
        {
            if (session is not null) await session.DisposeAsync();
        }
    }

    private async Task<List<Observed>> DiscoverAsync(NamedPipeJsonClient client, CancellationToken ct)
    {
        var states = new Dictionary<string, string>(StringComparer.Ordinal);
        long after = 0, through = 0;
        do
        {
            var epoch = after == 0 ? "" : _epoch;
            var page = await client.GetLocalCopyPageAsync(epoch, after, through, 64, ct).ConfigureAwait(false);
            LocalCopyReplay.ValidatePage(page, epoch, after, through, 64);
            if (page.Epoch != _epoch) throw new InvalidDataException("Unexpected engine restart.");
            foreach (var change in page.Entries)
            {
                var previous = states.GetValueOrDefault(change.OperationId);
                if ((previous, change.State) is not ((null, "accepted") or
                    ("accepted", "completed" or "failed" or "needsReview") or
                    ("completed" or "failed" or "needsReview", "acknowledged")))
                    throw new InvalidDataException("The copy history is inconsistent.");
                states[change.OperationId] = change.State;
            }
            after = page.NextSequence;
            through = page.HighWater;
        } while (after < through);
        var result = new List<Observed>();
        foreach (var (operation, state) in states)
        {
            if (state != "accepted") continue;
            if (result.Count >= 64) throw new InvalidDataException("Too many outstanding copies.");
            var id = Guid.ParseExact(operation, "N");
            var proposal = LocalCopyPilot.ReadTransfer(_profile, id, ct);
            if (!proposal.Accepted) throw new InvalidDataException("Missing copy acceptance.");
            result.Add(new(id, proposal.Source, proposal.Destination, proposal.Move, proposal.Replace));
        }
        return result;
    }

    private async Task FollowAsync(PilotSession session, List<Observed> active)
    {
        using var participant = _participant.Hold();
        var token = _detached.Token;
        try
        {
            while (active.Count != 0)
            {
                foreach (var item in active.ToArray())
                {
                    using var tick = CancellationTokenSource.CreateLinkedTokenSource(token);
                    tick.CancelAfter(TimeSpan.FromSeconds(5));
                    await item.Monitor.RefreshAsync(session.Client, _profile, tick.Token);
                    token.ThrowIfCancellationRequested();
                    var snapshot = item.Monitor.Snapshot!;
                    if (snapshot.Epoch != _epoch) throw new IOException("The engine changed.");
                    if (snapshot.Receipt is { } receipt)
                    {
                        item.End.TrySetResult(Outcome(item.Row, receipt, item.Replace));
                        active.Remove(item);
                    }
                    else if (item.Monitor.Progress is { Active: true } sample)
                        item.Row.ApplyExternalProgress(sample.BytesTransferred, sample.TotalBytes,
                            item.Move ? "Following the move" : "Following the copy engine", (ulong)sample.BytesTransferred);
                    else
                    {
                        // An acceptance without a live worker or a receipt
                        // needs the original owner to reconcile it.
                        Unconfirmed(item);
                        active.Remove(item);
                    }
                }
                if (active.Count != 0) await Task.Delay(400, token);
            }
        }
        catch (Exception)
        {
            foreach (var item in active) Unconfirmed(item);
        }
        finally { await session.DisposeAsync(); }

        static void Unconfirmed(Observed item)
        {
            item.Row.FinishWithErrors(ReviewMessage(item.Row, item.Id.ToString("N"), item.Replace), true, []);
            item.End.TrySetResult(TransferOperationStatus.Failed);
        }
    }
}
