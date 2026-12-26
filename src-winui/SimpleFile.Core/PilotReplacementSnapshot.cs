using System.Globalization;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// The managed reader mirrors local_copy/store/swap.rs. A receipt alone
// cannot say which object should be in the profile after Undo or Redo.
internal static class PilotReplacementSnapshot
{
    private readonly record struct Pair(string Original, string Replacement);

    // The caller validates the proposal and pins its ticket throughout the
    // read. Offline verification also compares the sealed digest of every
    // file, so it never needs a live engine or a write to the workspace.
    internal static string? RetainedOriginal(LocalDatabase db, IReadOnlyList<string> actions, LocalCopyReceipt? receipt)
    {
        using var row = db.Prepare("""
            SELECT p.checksum,p.existing_revision,p.selected_revision,p.destination,
                   a.intent_digest,a.status,a.reason,a.revision,a.checksum
            FROM proposal p CROSS JOIN copy_attempt a
            WHERE p.accepted=1 AND a.source_revision=p.selected_revision AND a.sequence=2 AND a.acknowledged=1
            """);
        if (db.Scalar("SELECT count(*) FROM copy_attempt") != 1 || !row.Read())
            throw new InvalidDataException("Missing acknowledged replacement attempt.");
        var proposal = row.Text(0);
        var original = row.Text(1);
        var source = row.Text(2);
        var destination = row.Text(3);
        var intent = row.Text(4);
        var status = row.Text(5);
        var reason = row.Text(6);
        var published = row.String(7);
        if (row.Text(8) != LocalCopyPilot.Checksum(intent, status, reason, published ?? "") || row.Read() ||
            receipt is not null && (receipt.IntentDigest != intent || receipt.Status != status ||
                receipt.Reason != reason || receipt.Revision != published))
            throw new InvalidDataException("Replacement ticket and terminal receipt disagree.");

        // Only a cancellation before staging can settle without an exchange.
        if ((status, reason, published) == ("failed", "cancelledBeforeStart", null))
        {
            if (actions.Count != 0 || db.Scalar("SELECT count(*) FROM replacement_steps") != 0 ||
                db.Scalar("SELECT count(*) FROM copy_stage") != 0)
                throw new InvalidDataException("Unexpected state after a cancelled replacement.");
            return null;
        }
        if (status != "completed" || reason != "published" || published is null)
            throw new InvalidDataException("Unsettled replacement.");
        CheckStage(db, destination, intent, source, original, published);
        return ReadExchanges(db, proposal, original, published, actions);
    }

    private static void CheckStage(LocalDatabase db, string destination, string intent, string source,
        string original, string published)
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
        if (input == existing || input == output || existing == output ||
            !stage.Read() || stage.Text(0) != intent || stage.Text(2) != output ||
            Path.GetDirectoryName(stage.Text(1)) != Path.GetDirectoryName(destination) ||
            !stage.Text(1).EndsWith(".sumafile-partial", StringComparison.Ordinal) || stage.Read())
            throw new InvalidDataException("Replacement publication differs from its staging evidence.");
    }

    private static string? ReadExchanges(LocalDatabase db, string proposal, string original, string published,
        IReadOnlyList<string> actions)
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
            if (before.Original != prior.Original || version > 0 && before.Replacement != prior.Replacement ||
                parked != expectedParked || after.Replacement != (version == 0 ? published : actions[version - 1]))
                throw new InvalidDataException("Replacement journal and history disagree.");
            prior = after;
        }
        if (rows.Read()) throw new InvalidDataException("Unexpected replacement history.");
        return actions.Count % 2 == 0 ? prior.Original : null;
    }
}
