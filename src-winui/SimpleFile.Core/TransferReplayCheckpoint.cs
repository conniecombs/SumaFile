using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// Both the frozen engine scan and the inactive Setup snapshot are contiguous.
// The desktop can lag it, but it cannot have observed a different history.
internal sealed class TransferReplayCheckpoint
{
    private readonly List<LocalCopyChange> _changes = [];
    private readonly Dictionary<string, LocalCopyReceipt> _receipts = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, LocalCopyReceipt> Receipts => _receipts;

    internal void Record(LocalCopyChange change)
    {
        _changes.Add(change);
        if (change.Receipt is { } receipt) _receipts.Add(change.OperationId, receipt);
    }

    internal void Verify(LocalDatabase db, bool requireAll, IReadOnlySet<string>? acknowledged = null)
    {
        using var projection = new LocalCopyProjection(db);
        projection.RequireCompatibleSchema();
        // The original flat-copy layout can have only some receipts saved.
        // Validate every row that is present, even in that layout.
        var saved = new HashSet<string>(StringComparer.Ordinal);
        using (var rows = db.Prepare("SELECT operation_id FROM copy_history"))
        {
            while (rows.Read())
            {
                var operation = rows.Text(0);
                if (!_receipts.TryGetValue(operation, out var receipt) || !saved.Add(operation))
                    throw new InvalidDataException("Unexpected or repeated projected receipt.");
                projection.RequireExisting(receipt);
            }
        }
        if (requireAll && saved.Count != _receipts.Count || acknowledged is not null && !acknowledged.IsSubsetOf(saved))
            throw new InvalidDataException("Missing projected receipt.");

        // Direct submission can save receipts before the first desktop scan.
        var tables = db.Scalar("""
            SELECT count(*) FROM sqlite_master WHERE type='table'
            AND name COLLATE NOCASE IN ('copy_replay_events','copy_replay_cursor')
            """);
        if (tables == 0) return;
        if (tables != 2) throw new InvalidDataException("Incomplete transfer replay schema.");
        var through = LocalCopyReplay.CheckSavedEvents(db, _changes, receipt =>
        {
            if (!saved.Contains(receipt.OperationId))
                throw new InvalidDataException("Missing projected receipt for a saved event.");
        });
        // A previous engine epoch or an ACK sent after the scan can leave a
        // stale cursor. It must still refer to an intact prefix on disk.
        using var cursor = db.Prepare("""
            SELECT id=1 AND typeof(epoch)='text' AND length(epoch)>0 AND instr(epoch,char(0))=0
                AND typeof(through_sequence)='integer' AND through_sequence BETWEEN 0 AND ?
            FROM copy_replay_cursor LIMIT 2
            """);
        if (cursor.Bind(1, through).Read() && (cursor.Long(0) != 1 || cursor.Read()))
            throw new InvalidDataException("Invalid transfer replay cursor.");
    }
}
