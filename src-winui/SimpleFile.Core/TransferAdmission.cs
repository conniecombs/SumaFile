using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal enum TransferWait { None, Paused, CheckingDrives, PathBusy, DriveBusy, ServiceFull, ActiveLimit }

/// <summary>One decision for both starting a queued transfer and explaining why it waits.</summary>
internal readonly record struct TransferAdmission(TransferWait Wait, string? Drive = null)
{
    internal bool CanStart => Wait == TransferWait.None;

    // Unresolved drives block the path check too. A large selection can still be building its path index.
    internal static TransferAdmission Decide(TransferOperationViewModel candidate,
        IReadOnlyList<TransferOperationViewModel> running, TransferWait slotLimit)
    {
        if (candidate.IsPaused) return new(TransferWait.Paused);
        if (candidate.Drives is null) return new(TransferWait.CheckingDrives);
        for (var i = 0; i < running.Count; i++)
            if (candidate.DestinationOverlaps(running[i])) return new(TransferWait.PathBusy);

        var busy = BusyDrive(candidate, running);
        if (busy is null) return new(slotLimit);
        // An unnamed fallback drive still blocks admission. Prefer the service explanation if available.
        if (string.IsNullOrWhiteSpace(busy.Name) && slotLimit == TransferWait.ServiceFull) return new(slotLimit);
        return new(TransferWait.DriveBusy, busy.Name);
    }

    private static readonly TransferDrive[] UnknownDrive = [new TransferDrive { Id = "", Kind = "unknown", Name = "" }];

    /// <summary>The drives a task counts on in the queue: its own, or the one unknown drive.</summary>
    private static TransferDrive[] QueueDrives(TransferOperationViewModel operation) =>
        operation.Drives is { Length: > 0 } drives ? drives : UnknownDrive;

    /// <summary>The first drive of a task that takes no further task now; null when each has room.</summary>
    private static TransferDrive? BusyDrive(TransferOperationViewModel operation,
        IReadOnlyList<TransferOperationViewModel> active)
    {
        foreach (var drive in QueueDrives(operation))
        {
            var inUse = 0;
            var limit = TransferManagerViewModel.TasksAtOnceOn(drive);
            for (var i = 0; i < active.Count; i++)
            {
                var running = active[i];
                if (!running.UsesTransferQueue || running.IsPaused) continue;
                foreach (var used in QueueDrives(running))
                {
                    if (!string.Equals(used.Id, drive.Id, StringComparison.Ordinal)) continue;
                    if (++inUse >= limit) return drive;
                    break; // A drive used for both input and output still counts once.
                }
            }
        }

        return null;
    }
}
