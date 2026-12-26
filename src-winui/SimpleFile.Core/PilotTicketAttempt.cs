using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// The service owns the terminal row. Check it against the live receipt
// during drain and read the same sealed evidence on offline rollback.
internal sealed record PilotTicketAttempt(string Proposal, string Original, string Selected, string Destination,
    string Intent, string Status, string Reason, string? Published, string Source)
{
    internal static PilotTicketAttempt Read(LocalDatabase db, LocalCopyReceipt? receipt, bool replacement)
    {
        // Only a v9 exchange selects an existing destination.
        var selected = replacement ? "p.existing_revision" : "p.selected_revision";
        using var row = db.Prepare($"""
            SELECT p.checksum,{selected},p.selected_revision,p.destination,
                   a.intent_digest,a.status,a.reason,a.revision,a.checksum,p.source
            FROM proposal p CROSS JOIN copy_attempt a
            WHERE p.accepted=1 AND a.source_revision=p.selected_revision AND a.sequence=2 AND a.acknowledged=1
            """);
        if (db.Scalar("SELECT count(*) FROM copy_attempt") != 1 || !row.Read())
            throw new InvalidDataException("Missing acknowledged terminal attempt.");
        var proposal = row.Text(0);
        var original = row.Text(1);
        var source = row.Text(2);
        var destination = row.Text(3);
        var intent = row.Text(4);
        var status = row.Text(5);
        var reason = row.Text(6);
        var published = row.String(7);
        var path = row.Text(9);
        if (row.Text(8) != LocalCopyPilot.Checksum(intent, status, reason, published ?? "") || row.Read() ||
            receipt is not null && (receipt.IntentDigest != intent || receipt.Status != status ||
                receipt.Reason != reason || receipt.Revision != published))
            throw new InvalidDataException("Transfer ticket and terminal receipt disagree.");
        return new(proposal, original, source, destination, intent, status, reason, published, path);
    }
}
