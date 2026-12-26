using System.Globalization;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// The managed reader mirrors local_copy/store/swap.rs. A receipt alone
// cannot say which object should be in the profile after Undo or Redo.
internal static class PilotExchangeSnapshot
{
    private readonly record struct Pair(string Original, string Replacement);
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
        CheckStage(db, destination, intent, source, original, published, verifiedMove);
        var last = ReadExchanges(db, proposal, original, published, actions, verifiedMove);
        return new(path, destination, original, last.Original, last.Replacement, actions.Count % 2 == 1);
    }

    private static void CheckStage(LocalDatabase db, string destination, string intent, string source,
        string original, string published, bool verifiedMove)
    {
        static string Identity(string revision)
        {
            if (!LocalCopyPilot.SameMovedFile(revision, revision))
                throw new InvalidDataException("Missing replacement file identity.");
            return revision[..revision.IndexOf('.', revision.IndexOf('.') + 1)];
        }

        using var stage = db.Prepare("SELECT intent_digest,path,file_id FROM copy_stage");
        var input = Identity(source);
        var existing = Identity(original);
        var output = Identity(published);
        if ((verifiedMove ? !LocalCopyPilot.VerifiedPublication(source, published) : input == existing) ||
            input == output || existing == output ||
            !stage.Read() || stage.Text(0) != intent || stage.Text(2) != output ||
            Path.GetDirectoryName(stage.Text(1)) != Path.GetDirectoryName(destination) ||
            !stage.Text(1).EndsWith(".sumafile-partial", StringComparison.Ordinal) || stage.Read())
            throw new InvalidDataException("Replacement publication differs from its staging evidence.");
    }

    private static Pair ReadExchanges(LocalDatabase db, string proposal, string original, string published,
        IReadOnlyList<string> actions, bool verifiedMove)
    {
        using var rows = db.Prepare("""
            SELECT version,phase,original,replacement,checksum,typeof(version) FROM replacement_steps
            ORDER BY version, CASE phase WHEN 'prepared' THEN 0 WHEN 'parked' THEN 1 ELSE 2 END
            """);
        Pair Read(long version, string phase)
        {
            if (!rows.Read() || rows.Text(5) != "integer" || rows.Long(0) != version || rows.Text(1) != phase)
                throw new InvalidDataException("Missing replacement step.");
            var pair = new Pair(rows.Text(2), rows.Text(3));
            if (!LocalCopyPilot.SameMovedFile(original, pair.Original) ||
                !LocalCopyPilot.SameMovedFile(published, pair.Replacement) ||
                rows.Text(4) != LocalCopyPilot.Checksum("replace-step-v1", proposal, version.ToString(CultureInfo.InvariantCulture),
                    phase, pair.Original, pair.Replacement))
                throw new InvalidDataException("Damaged replacement step.");
            return pair;
        }

        var prior = new Pair(original, published);
        for (var version = 0; version <= actions.Count; version++)
        {
            var before = Read(version, "prepared");
            var parked = Read(version, "parked");
            var after = Read(version, "published");
            var undo = version % 2 == 1;
            // Each rename may advance only its own object's change time.
            // Only the new copy's revision is recorded in the history ledger.
            var expectedParked = undo ? new Pair(before.Original, after.Replacement)
                : new Pair(after.Original, before.Replacement);
            // A verified move already published the copy before the first
            // prepared step. A replacement still has to rename its stage.
            if (before.Original != prior.Original || (version > 0 || verifiedMove) && before.Replacement != prior.Replacement ||
                parked != expectedParked || after.Replacement != (version == 0 ? published : actions[version - 1]))
                throw new InvalidDataException("Replacement journal and history disagree.");
            prior = after;
        }
        if (rows.Read()) throw new InvalidDataException("Unexpected replacement history.");
        return prior;
    }
}
