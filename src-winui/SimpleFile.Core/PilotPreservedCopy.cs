using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// A preserved review is an explicit decision to leave files alone. It
// cannot authorize a retry, a history operation or a fresh publication.
internal sealed record PilotPreservedCopy(string Command, string Destination, string Stamp)
{
    internal static Dictionary<string, PilotPreservedCopy> Read(LocalDatabase db, int catalog, int selection,
        IReadOnlyDictionary<string, LocalCopyReceipt>? receipts)
    {
        var result = new Dictionary<string, PilotPreservedCopy>(StringComparer.Ordinal);
        var pending = db.Scalar("SELECT count(*) FROM pending");
        var ledger = db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='reviews'");
        if (catalog < 5)
        {
            if (pending != 0 || ledger != 0 || receipts?.Values.Any(r => r.Status == "needsReview") == true)
                throw new InvalidDataException("Unexpected pending or reviewed work.");
            return result;
        }
        if (selection < PilotSelection.PreservedReviews || ledger != 1 || pending is < 1 or > 4096 ||
            db.Scalar("SELECT count(*) FROM reviews") != pending ||
            db.Scalar("SELECT EXISTS(SELECT id FROM used_commands GROUP BY id HAVING count(*)<>1)") != 0)
            throw new InvalidDataException("Incomplete or incompatible preservation ledger.");

        // Catalog v5 adds the review table while keeping the original pending
        // names. Version zero is a terminal review, never an interrupted Undo.
        using var rows = db.Prepare("""
            SELECT r.operation, r.id, r.checksum, p.destination, p.checksum
            FROM reviews r JOIN pending p ON p.operation=r.operation
            JOIN used_commands u ON u.id=r.id WHERE r.version=0
            """);
        while (rows.Read())
        {
            var operation = rows.Text(0);
            var command = rows.Text(1);
            var destination = rows.Text(3);
            if (!Canonical(operation) || !Canonical(command) || operation == command ||
                rows.Text(4) != LocalCopyPilot.Checksum(operation, destination) ||
                !result.TryAdd(operation, new(command, destination, rows.Text(2))))
                throw new InvalidDataException("Conflicting review or pending destination.");
        }
        if (result.Count != pending || receipts is not null &&
            !result.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(
                receipts.Values.Where(r => r.Status == "needsReview").Select(r => r.OperationId)))
            throw new InvalidDataException("Only preserved terminal copies can leave review.");
        return result;

        static bool Canonical(string text) => Guid.TryParseExact(text, "N", out var id) &&
            id != Guid.Empty && text == id.ToString("N");
    }

    internal PilotInterruptedPublication? CheckTicket(LocalDatabase db, long layout, string profile,
        string operation, LocalCopyReceipt? receipt)
    {
        if (layout is not (4 or 5) || db.Scalar("SELECT count(*) FROM sqlite_master WHERE name='replacement_steps'") != 0)
            throw new InvalidDataException("Only interrupted plain copies can be carried through trial.");

        using var row = db.Prepare("""
            SELECT p.id,p.destination,a.intent_digest,a.checksum,p.source,p.checksum,a.source_revision
            FROM proposal p CROSS JOIN copy_attempt a
            WHERE p.accepted=1 AND a.sequence=2 AND a.acknowledged=1 AND a.status='needsReview'
              AND a.reason='interrupted' AND a.revision IS NULL
            """);
        if (db.Scalar("SELECT count(*) FROM copy_attempt") != 1 || !row.Read() ||
            row.Text(0) != operation || row.Text(1) != Destination)
            throw new InvalidDataException("Missing acknowledged interruption.");
        var intent = row.Text(2);
        var source = row.Text(4);
        var accepted = row.Text(6);
        if (intent != LocalCopyPilot.Checksum(LocalCopyPilot.CopyIntentTag, profile, row.Text(5), accepted) ||
            row.Text(3) != LocalCopyPilot.Checksum(intent, "needsReview", "interrupted", "") || row.Read() ||
            Stamp != LocalCopyPilot.Checksum("preserve-v1", operation, operation + "-1-terminal", intent, Command, "0") ||
            receipt is not null && (receipt.IntentDigest != intent || receipt.Reason != "interrupted" ||
                receipt.Source != source || receipt.SourceRevision != accepted || receipt.Destination != Destination || receipt.UndoEligible))
            throw new InvalidDataException("The review does not identify the original interruption.");
        using var stage = db.Prepare("SELECT intent_digest,path,file_id FROM copy_stage");
        if (!stage.Read()) return null;
        var publication = new PilotInterruptedPublication(source, accepted, Destination, stage.Text(1), stage.Text(2));
        if (stage.Text(0) != intent || stage.Read())
            throw new InvalidDataException("Unexpected staging evidence for this interrupted copy.");
        return publication;
    }
}
