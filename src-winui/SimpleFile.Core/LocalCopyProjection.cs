using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// One connection, one projection. Reuse the statements across a page or
// an installation check. No statement stays active across an IPC call.
internal sealed class LocalCopyProjection(LocalDatabase db) : IDisposable
{
    private LocalDatabase.Statement? _insert;
    private LocalDatabase.Statement? _match;
    private LocalDatabase.Statement? _lookup;
    private LocalDatabase.Statement? _prior;
    private LocalDatabase.Statement? _insertEvent;
    private LocalDatabase.Statement? _matchEvent;

    // Check inside the same snapshot as the read, write or update trial.
    // A trigger could change another receipt, even when saving the cursor.
    internal void RequireCompatibleSchema()
    {
        if (db.Scalar("""
            SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type IN ('trigger','view')
                AND tbl_name COLLATE NOCASE IN ('copy_history','copy_replay_events','copy_replay_cursor'))
            """) != 0)
            throw new InvalidDataException("Unexpected transfer history schema.");
    }

    internal void Write(LocalCopyReceipt receipt)
    {
        _insert ??= db.Prepare("""
            INSERT INTO copy_history(receipt_id,operation_id,attempt_id,intent_digest,status,source,
                destination,revision,source_revision,sequence,reason,undo_eligible)
            VALUES(?,?,?,?,?,?,?,?,?,?,?,?) ON CONFLICT(receipt_id) DO NOTHING
            """);
        Bind(_insert, receipt).Run();
        RequireExisting(receipt);
    }

    internal void RequireExisting(LocalCopyReceipt receipt)
    {
        if (!Contains(receipt))
            throw new InvalidDataException("Missing or conflicting projected receipt.");
    }

    internal void RecordChange(LocalCopyChange change)
    {
        var phase = LocalCopyReplay.Phase(change.State);
        // A terminal change or ACK may follow its predecessor on another page. Verify it
        // inside the page transaction even when another window already committed the page.
        if (phase > 1)
        {
            _prior ??= db.Prepare("""
                SELECT 1 FROM copy_replay_events WHERE operation_id=? AND phase=? AND sequence<?
                """);
            var found = _prior.Bind(1, change.OperationId).Bind(2, phase - 1).Bind(3, change.Sequence).Read();
            _prior.Reset();
            if (!found) throw new InvalidDataException("Missing prior local copy change.");
        }
        _insertEvent ??= db.Prepare("""
            INSERT INTO copy_replay_events(sequence,operation_id,phase,state)
            VALUES(?,?,?,?) ON CONFLICT DO NOTHING
            """);
        BindEvent(_insertEvent, change, phase).Run();
        if (db.Changes != 0) return;
        _matchEvent ??= db.Prepare("""
            SELECT 1 FROM copy_replay_events WHERE sequence=? AND operation_id=? AND phase=? AND state=?
            """);
        var exact = BindEvent(_matchEvent, change, phase).Read();
        _matchEvent.Reset();
        if (!exact) throw new InvalidDataException("A previously recorded local copy change was replaced.");
    }

    private static LocalDatabase.Statement BindEvent(LocalDatabase.Statement row, LocalCopyChange change, int phase) =>
        row.Bind(1, change.Sequence).Bind(2, change.OperationId).Bind(3, phase).Bind(4, change.State);

    // Match both identities and every saved field, including a null
    // revision. A row count cannot establish that the values survived.
    internal bool Contains(LocalCopyReceipt receipt)
    {
        _match ??= db.Prepare("""
            SELECT receipt_id=?1 COLLATE BINARY AND operation_id=?2 COLLATE BINARY
                AND attempt_id=?3 COLLATE BINARY AND intent_digest=?4 COLLATE BINARY
                AND status=?5 COLLATE BINARY AND source=?6 COLLATE BINARY
                AND destination=?7 COLLATE BINARY AND revision IS ?8 COLLATE BINARY
                AND source_revision=?9 COLLATE BINARY AND sequence=?10
                AND reason=?11 COLLATE BINARY AND undo_eligible=?12
            FROM copy_history WHERE receipt_id=?1 OR operation_id=?2
            """);
        var row = Bind(_match, receipt);
        var exact = row.Read() && row.Int(0) == 1 && !row.Read();
        row.Reset();
        return exact;
    }

    // A later page can contain just the ACK. Read the earlier projection
    // for ticket validation, then check it again inside the page commit.
    internal LocalCopyReceipt? Find(string operation)
    {
        _lookup ??= db.Prepare("""
            SELECT receipt_id,operation_id,attempt_id,intent_digest,status,source,destination,
                revision,source_revision,sequence,reason,undo_eligible
            FROM copy_history WHERE operation_id=?
            """);
        var row = _lookup.Bind(1, operation);
        LocalCopyReceipt? result = row.Read() ? new()
        {
            ReceiptId = row.Text(0), OperationId = row.Text(1), AttemptId = row.Text(2),
            IntentDigest = row.Text(3), Status = row.Text(4), Source = row.Text(5),
            Destination = row.Text(6), Revision = row.String(7), SourceRevision = row.Text(8),
            Sequence = row.Long(9), Reason = row.Text(10), UndoEligible = row.Long(11) == 1,
        } : null;
        row.Reset();
        return result;
    }

    private static LocalDatabase.Statement Bind(LocalDatabase.Statement row, LocalCopyReceipt receipt) =>
        row.Bind(1, receipt.ReceiptId).Bind(2, receipt.OperationId).Bind(3, receipt.AttemptId)
            .Bind(4, receipt.IntentDigest).Bind(5, receipt.Status).Bind(6, receipt.Source)
            .Bind(7, receipt.Destination).Bind(8, receipt.Revision).Bind(9, receipt.SourceRevision)
            .Bind(10, receipt.Sequence).Bind(11, receipt.Reason).Bind(12, receipt.UndoEligible ? 1 : 0);

    public void Dispose()
    {
        _prior?.Dispose();
        _insertEvent?.Dispose();
        _matchEvent?.Dispose();
        _lookup?.Dispose();
        _match?.Dispose();
        _insert?.Dispose();
    }
}
