using System.Globalization;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// Ordinary Setup has no running engine to page. Rebuild the ordered stream
// from the pinned index once, then match each ticket as it is opened.
internal sealed class UpdateCatalogCheckpoint
{
    private readonly TransferReplayCheckpoint _replay = new();
    private readonly Dictionary<string, string> _accepted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _acknowledged = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Destination, string Guard)> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _actions = new(StringComparer.Ordinal);
    private Dictionary<string, string?> _interrupted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _skips = new(StringComparer.Ordinal);

    internal bool RequiresHistory => _acknowledged.Count != 0;

    internal void Read(LocalDatabase db, long version)
    {
        var ids = UpdateTransferCheckpoint.ReadCatalog(db, version);
        long sequence = 0;
        var compacted = new HashSet<string>(StringComparer.Ordinal);
        using var rows = db.Prepare("""
            SELECT seq,operation,phase,digest,body,checksum,
                typeof(seq)='integer' AND typeof(phase)='integer'
                AND typeof(operation)='text' AND length(CAST(operation AS BLOB))=32
                AND typeof(digest)='text' AND length(CAST(digest AS BLOB))=64
                AND typeof(checksum)='text' AND length(CAST(checksum AS BLOB))=64
                AND typeof(body)='text' AND length(CAST(body AS BLOB)) BETWEEN 1 AND 1048576
                AND instr(body,char(0))=0
            FROM changes ORDER BY seq
            """);
        while (rows.Read())
        {
            if (rows.Long(6) != 1 || rows.Long(0) != ++sequence)
                throw new InvalidDataException("Missing or malformed transfer event.");
            var operation = rows.Text(1);
            var digest = rows.Text(3);
            var change = StoredCopyChange.Read(sequence, operation, digest, rows.Text(4), rows.Text(5), out var retained);
            var phase = LocalCopyReplay.Phase(change.State);
            if (rows.Long(2) != phase || !Next(phase, operation, digest))
                throw new InvalidDataException("Out-of-order or inconsistent transfer event.");
            if (retained) compacted.Add(operation);
            _replay.Record(change);
        }

        var hasRetention = ((version - 1) & 2) != 0;
        if (!ids.SetEquals(_accepted.Keys) || !compacted.IsSubsetOf(_acknowledged)
            || hasRetention != (compacted.Count != 0)
            || (db.Scalar("SELECT count(*) FROM pragma_table_info('profile') WHERE name='compacted'") == 1) != hasRetention
            || hasRetention && db.Scalar("SELECT compacted FROM profile WHERE id=1") != compacted.Count
            || ids.Count - compacted.Count > 4096)
            throw new InvalidDataException("Invalid transfer retention ledger.");

        TransferControlLedger.Verify(db, version, _skips);
        var reviewed = ReadReviews(db, version, out var preservedHistory);
        _interrupted = TransferHistoryLedger.Verify(db, version, _replay.Receipts, _actions,
            acknowledged: _acknowledged, preserved: preservedHistory);
        // Preserved reviews keep their reservations, without using an active slot.
        using var pending = db.Prepare("SELECT operation,destination,checksum FROM pending");
        while (pending.Read())
        {
            if (_pending.Count >= 64 + reviewed || !_pending.TryAdd(pending.Text(0), (pending.Text(1), pending.Text(2))))
                throw new InvalidDataException("Invalid destination reservation.");
        }
    }

    private int ReadReviews(LocalDatabase db, long version, out Dictionary<string, long> history)
    {
        history = new(StringComparer.Ordinal);
        var present = db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='reviews'") == 1;
        if (present != (version >= 5)) throw new InvalidDataException("Unexpected review format.");
        if (!present) return 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        using var rows = db.Prepare("""
            SELECT id, operation, version, checksum, typeof(version)='integer'
            FROM reviews
            """);
        while (rows.Read())
        {
            var command = rows.Text(0);
            var operation = rows.Text(1);
            var step = rows.Long(2);
            if (rows.Long(4) != 1 || step is < 0 or > 64 || !seen.Add(operation) || !_acknowledged.Contains(operation)
                || !Guid.TryParseExact(command, "N", out var id) || id == Guid.Empty || command == operation
                || command != id.ToString("N") || !_replay.Receipts.TryGetValue(operation, out var receipt)
                || rows.Text(3) != LocalCopyPilot.Checksum("preserve-v1", operation, receipt.ReceiptId,
                    receipt.IntentDigest, command, step.ToString(CultureInfo.InvariantCulture))
                || (step == 0 ? receipt.Status != "needsReview" : !receipt.UndoEligible))
                throw new InvalidDataException("Inconsistent transfer review.");
            if (step != 0) history.Add(operation, step);
        }
        if (seen.Count == 0 || seen.Count != db.Scalar("SELECT count(*) FROM reviews"))
            throw new InvalidDataException("Missing transfer review.");
        return seen.Count - history.Count;
    }

    private bool Next(int phase, string operation, string digest)
    {
        if (phase == 1) return _accepted.TryAdd(operation, digest);
        if (_accepted.GetValueOrDefault(operation) != digest) return false;
        var terminal = _replay.Receipts.ContainsKey(operation);
        return phase == 2 ? !terminal : terminal && _acknowledged.Add(operation);
    }

    internal void CheckTicket(LocalDatabase db, string profile, Guid id)
    {
        var proposal = LocalCopyPilot.ReadStoredIntent(db, profile, id);
        var operation = id.ToString("N");
        if (!proposal.Accepted)
        {
            if (db.Scalar("SELECT count(*) FROM sqlite_master WHERE name IN ('copy_attempt','copy_stage','replacement_steps')") != 0)
                throw new InvalidDataException("An unaccepted ticket contains an attempt.");
            return;
        }
        if (!_accepted.Remove(operation, out var digest))
            throw new InvalidDataException("Unrecorded transfer acceptance.");
        if (_replay.Receipts.TryGetValue(operation, out var receipt))
        {
            LocalCopyPilot.ValidateOutcome(profile, proposal, receipt);
            LocalCopyPilot.RequireTerminal(db, receipt, _acknowledged.Contains(operation));
        }
        else LocalCopyPilot.RequirePendingAttempt(db, profile, proposal, digest);

        CheckPublication(db, proposal, operation, digest, receipt);
        if (receipt is not null && receipt.Status != "needsReview") return;
        if (!_pending.Remove(operation, out var reservation) || reservation.Destination != proposal.Destination
            || reservation.Guard != PendingGuard(operation, proposal))
            throw new InvalidDataException("Transfer and destination reservation disagree.");
    }

    private void CheckPublication(LocalDatabase db, LocalCopyPilot.Intent proposal, string operation,
        string digest, LocalCopyReceipt? receipt)
    {
        var stage = TransferStageEvidence.Read(db, digest, proposal.Destination, proposal.Replace);
        var exchanged = proposal.Replace || proposal.VerifiedMove;
        var interrupted = _interrupted.TryGetValue(operation, out var partner);
        if (db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='replacement_steps'") != (exchanged ? 1 : 0) ||
            stage is not null && (proposal.Folder || proposal.Layout == 7 || receipt?.Reason == "cancelledBeforeStart") ||
            _skips.Remove(operation) && (proposal.Layout is not (4 or 5) || stage is not null || receipt?.Reason != "destinationExists"))
            throw new InvalidDataException("Unexpected transfer evidence.");
        if (exchanged)
        {
            var original = proposal.ReplacementRevision ?? proposal.Revision!;
            if (interrupted && partner != TransferStageEvidence.FileIdentity(original))
                throw new InvalidDataException("History lost the identity of the original file.");
            TransferExchangeLedger.Read(db, proposal.Digest, proposal.Revision!, original, receipt?.Revision,
                stage?.Identity, _actions.GetValueOrDefault(operation) ?? [], proposal.VerifiedMove,
                interrupted || receipt is null || receipt.Status == "needsReview");
        }
        else if (partner is not null || receipt is { Reason: "published", Revision: { } revision } &&
                 (stage?.Identity != TransferStageEvidence.FileIdentity(revision) ||
                  stage.Identity == TransferStageEvidence.FileIdentity(receipt.SourceRevision)))
            throw new InvalidDataException("Copy publication and staging evidence disagree.");
    }

    private static string PendingGuard(string operation, LocalCopyPilot.Intent intent)
    {
        if (intent.Layout != 7) return LocalCopyPilot.Checksum(operation, intent.Destination);
        var parts = intent.Revision?.Split('.');
        if (parts is not { Length: >= 3 }) throw new InvalidDataException("Invalid move identity.");
        var identity = parts[0] + "." + parts[1];
        var checksum = LocalCopyPilot.Checksum("move-pending-v1", operation, intent.Destination, identity);
        return $"move-v1:{identity}:{checksum}";
    }

    internal void RequireAllTickets()
    {
        if (_accepted.Count != 0 || _pending.Count != 0 || _skips.Count != 0)
            throw new InvalidDataException("Missing transfer ticket or unmatched reservation.");
    }

    internal void VerifyHistory(LocalDatabase db) => _replay.Verify(db, requireAll: false, _acknowledged);
}
