using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal static class PilotFolderSnapshot
{
    internal static void Check(LocalDatabase db, string profile, Guid id, IReadOnlyList<string>? actions,
        LocalCopyReceipt? receipt, CancellationToken ct)
    {
        if (actions is not null || db.Scalar("SELECT count(*) FROM copy_stage") != 0 ||
            db.Scalar("SELECT count(*) FROM sqlite_master WHERE name='replacement_steps'") != 0)
            throw new InvalidDataException("Unexpected file history or staging data in a folder ticket.");

        var attempt = PilotTicketAttempt.Read(db, receipt, replacement: false);
        // A collision belongs to someone else. Never inspect or adopt that entry.
        if (attempt is { Status: "failed", Reason: "destinationExists" or "cancelledBeforeStart", Published: null })
            return;
        if (attempt is not { Status: "completed", Reason: "folderCreated", Published: { } created } ||
            !LocalCopyPilot.FolderPublication(attempt.Selected, created))
            throw new InvalidDataException("Folder creation needs review.");

        using var parents = LocalCopyScope.Hold(profile, Path.GetDirectoryName(attempt.Source)!,
            Path.GetDirectoryName(attempt.Destination)!);
        LocalCopyPilot.CheckHistoryParents(profile, id, ct, snapshot: true);
        using var source = FileRevision.HoldCopyFolder(attempt.Source, exactLeaf: true);
        using var destination = FileRevision.HoldCopyFolder(attempt.Destination, exactLeaf: true);
        // Child writes change timestamps. Compare volume, ID and creation time.
        if (!FileRevision.SameFolder(attempt.Source, attempt.Selected) ||
            !FileRevision.SameFolder(attempt.Destination, created))
            throw new InvalidDataException("A folder was replaced after creation.");
    }
}
