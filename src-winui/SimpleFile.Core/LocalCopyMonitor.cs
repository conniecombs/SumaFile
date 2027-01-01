using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// A read-only observer of one operation in one service epoch. A sample can be lost, repeated
/// or already out of date. Only a validated snapshot can advance the durable state.
/// </summary>
internal sealed class LocalCopyMonitor
{
    private readonly Guid _id;
    private LocalCopyProgress? _last;
    private int _refreshing;

    internal LocalCopyMonitor(Guid id)
    {
        if (id == Guid.Empty) throw new ArgumentException("Expected a local copy ID.", nameof(id));
        _id = id;
    }

    internal LocalCopySnapshot? Snapshot { get; private set; }
    internal LocalCopyProgress? Progress { get; private set; }

    // Return the proposal validated alongside a new terminal result. This
    // avoids a second ticket open for rendering without caching it across ticks.
    internal async Task<LocalCopyPilot.Intent?> RefreshAsync(NamedPipeJsonClient client, string profile,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        // Skip overlapping ticks instead of queuing a backlog of obsolete samples.
        if (Interlocked.Exchange(ref _refreshing, 1) != 0) return null;
        try
        {
            LocalCopyPilot.Intent? transfer = null;
            if (Snapshot is not { State: "accepted", Receipt: null })
                transfer = await RefreshSnapshotAsync(client, profile, ct).ConfigureAwait(false);
            if (Snapshot is not { State: "accepted", Receipt: null } active) return transfer;

            var sample = await client.GetLocalCopyProgressAsync(active.Epoch, active.OperationId, ct)
                .ConfigureAwait(false);
            if (ApplyProgress(sample)) return null;
            return await RefreshSnapshotAsync(client, profile, ct).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _refreshing, 0);
        }
    }

    private async Task<LocalCopyPilot.Intent?> RefreshSnapshotAsync(NamedPipeJsonClient client, string profile,
        CancellationToken ct)
    {
        var (snapshot, transfer) = await LocalCopyPilot.ReadSnapshotWithIntentAsync(client, profile, _id, Snapshot, ct)
            .ConfigureAwait(false);
        ApplySnapshot(snapshot);
        return transfer;
    }

    internal void ApplySnapshot(LocalCopySnapshot snapshot)
    {
        LocalCopyPilot.ValidateSnapshot(_id, snapshot, Snapshot);
        if (snapshot.Receipt is { } receipt) LocalCopyPilot.ValidateReceiptShape(_id, receipt);
        if (snapshot.State != "accepted" || snapshot.Receipt is not null) Progress = null;
        Snapshot = snapshot;
    }

    // False requests a single authoritative read, never a retry loop or recovery action.
    internal bool ApplyProgress(LocalCopyProgress sample)
    {
        if (Snapshot is not { } current || sample.Epoch != current.Epoch || sample.OperationId != current.OperationId)
            throw new InvalidDataException("The progress sample belongs to a different copy or service session.");
        if (!sample.Active)
        {
            if (sample.Sample != 0 || sample.BytesTransferred != 0 || sample.TotalBytes != 0)
                throw new InvalidDataException("An inactive copy cannot report progress counters.");
            // Keep the last sample number so an old reply cannot resurrect the progress bar.
            Progress = null;
            return false;
        }
        if (sample.Sample < 1 || sample.BytesTransferred < 0 || sample.BytesTransferred > sample.TotalBytes)
            throw new InvalidDataException("Invalid local copy progress counters.");
        if (current.State != "accepted" || current.Receipt is not null || _last is { } last && sample.Sample <= last.Sample)
            return false;
        if (_last is { } prior && (sample.TotalBytes != prior.TotalBytes || sample.BytesTransferred < prior.BytesTransferred))
            throw new InvalidDataException("The local copy progress counters changed inconsistently.");
        Progress = _last = sample;
        return true;
    }
}
