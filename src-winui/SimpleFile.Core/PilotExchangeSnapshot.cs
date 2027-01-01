using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// The managed reader mirrors local_copy/store/swap.rs. A receipt alone
// cannot say which object should be in the profile after Undo or Redo.
internal static class PilotExchangeSnapshot
{
    internal sealed record State(string Source, string Destination, string SelectedOriginal, string Original,
        string Published, bool Undone);

    // The caller validates the proposal and pins its ticket throughout the
    // read. Offline verification also compares the sealed digest of every
    // file, so it never needs a live engine or a write to the workspace.
    internal static State? Read(LocalDatabase db, IReadOnlyList<string> actions, LocalCopyReceipt? receipt,
        bool verifiedMove)
    {
        var (proposal, original, source, destination, intent, status, reason, published, path) =
            PilotTicketAttempt.Read(db, receipt, replacement: !verifiedMove);

        // A late collision can stop a verified move before staging.
        if (status == "failed" && published is null &&
            (reason == "cancelledBeforeStart" || verifiedMove && reason == "destinationExists"))
        {
            if (actions.Count != 0 || db.Scalar("SELECT count(*) FROM replacement_steps") != 0 ||
                db.Scalar("SELECT count(*) FROM copy_stage") != 0)
                throw new InvalidDataException("Unexpected state after a cancelled replacement.");
            return null;
        }
        if (status != "completed" || reason != (verifiedMove ? "verifiedMove" : "published") || published is null)
            throw new InvalidDataException("Unsettled replacement.");
        var stage = TransferStageEvidence.Read(db, intent, destination, replace: !verifiedMove);
        var last = TransferExchangeLedger.Read(db, proposal, source, original, published, stage?.Identity,
            actions, verifiedMove, interrupted: false) ?? throw new InvalidDataException("Missing exchange.");
        return new(path, destination, original, last.Original, last.Replacement, actions.Count % 2 == 1);
    }
}
