using System.Globalization;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// One reader for the offline trial and the production handoff. A sealed
// trial also needs each revision for its checks of the physical files.
internal static class TransferHistoryLedger
{
    // Return only explicitly preserved interruptions. Exchange actions also
    // name the original file that may already have moved during the action.
    internal static Dictionary<string, string?> Verify(LocalDatabase db, long version,
        IReadOnlyDictionary<string, LocalCopyReceipt>? receipts,
        Dictionary<string, List<string>> history, IReadOnlySet<string>? acknowledged = null,
        Dictionary<string, long>? preserved = null)
    {
        var interrupted = new Dictionary<string, string?>(StringComparer.Ordinal);
        var tables = db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('history_heads','history_actions')");
        if (version % 2 != 0)
        {
            if (tables != 0 || preserved?.Count > 0) throw new InvalidDataException("Unexpected history ledger.");
            return interrupted;
        }
        if (tables != 2 || db.Scalar("SELECT count(*) FROM history_heads") is < 1 or > TransferStorage.MaxIdentities ||
            db.Scalar("""
                SELECT EXISTS(SELECT 1 FROM history_heads h LEFT JOIN history_actions a
                ON a.operation=h.operation AND a.version=h.version
                WHERE typeof(h.pending)<>'integer' OR typeof(h.version)<>'integer' OR typeof(h.checksum)<>'text'
                OR h.pending IS NOT (a.revision IS NULL) OR h.version NOT BETWEEN 1 AND 64 OR a.checksum IS NOT h.checksum
                OR (SELECT count(*) FROM history_actions WHERE operation=h.operation)<>h.version)
                """) != 0)
            throw new InvalidDataException("Incomplete history transition.");
        using var rows = db.Prepare("""
            SELECT a.operation,a.id,a.version,a.digest,a.revision,a.checksum,h.version,
                typeof(a.operation)='text' AND typeof(a.id)='text' AND typeof(a.version)='integer'
                AND typeof(a.digest)='text' AND typeof(a.revision) IN ('text','null') AND typeof(a.checksum)='text'
            FROM history_actions a LEFT JOIN history_heads h ON h.operation=a.operation
            ORDER BY a.operation,a.version
            """);
        string? last = null;
        long previous = 0;
        while (rows.Read())
        {
            var operation = rows.Text(0);
            var command = rows.Text(1);
            var step = rows.Long(2);
            var revision = rows.String(4);
            if (rows.Int(7) != 1 || step != (operation == last ? previous + 1 : 1) || step > rows.Long(6) ||
                !Guid.TryParseExact(command, "N", out var id) || id == Guid.Empty ||
                command != id.ToString("N") || command == operation || acknowledged?.Contains(operation) == false)
                throw new InvalidDataException("Incomplete history action.");
            previous = step;
            last = operation;
            if (revision is null && (preserved is null || step != rows.Long(6) ||
                !preserved.Remove(operation, out var reviewed) || reviewed != step))
                throw new InvalidDataException("Unresolved history action.");
            if (receipts is not null)
            {
                if (!receipts.TryGetValue(operation, out var receipt) || !receipt.UndoEligible ||
                    rows.Text(3) != receipt.IntentDigest || revision is not null && !SamePublication(receipt, revision))
                    throw new InvalidDataException("History no longer matches the publication.");
                var partner = CheckStamp(receipt, command, step, revision, rows.Text(5));
                if (revision is null) interrupted.Add(operation, partner);
            }
            if (revision is null) continue;
            if (step == 1) history.Add(operation, []);
            history[operation].Add(revision);
        }
        if (preserved?.Count > 0) throw new InvalidDataException("Missing reviewed history action.");
        return interrupted;
    }

    private static string? CheckStamp(LocalCopyReceipt receipt, string command, long step, string? revision, string stamp)
    {
        string? identity = null;
        var checksum = LocalCopyPilot.Checksum("copy-history-v1", receipt.ReceiptId, receipt.IntentDigest, command,
            step.ToString(CultureInfo.InvariantCulture), revision ?? "");
        if (revision is null && stamp.Split(':') is ["replace-v1", { Length: > 0 } partner, _])
        {
            var digest = LocalCopyPilot.Checksum("replace-history-v1", checksum, partner);
            checksum = $"replace-v1:{partner}:{digest}";
            identity = partner;
        }
        if (stamp != checksum) throw new InvalidDataException("Invalid history action checksum.");
        return identity;
    }

    // A rename may advance ChangeTime but cannot change any other field.
    internal static bool SamePublication(LocalCopyReceipt receipt, string? current)
    {
        var original = receipt.Revision;
        if (original is null || current is null || current.Length > 6 * 32 + 5) return false;
        if (receipt.Reason is "moved" or "verifiedMove") return LocalCopyPilot.SameMovedFile(original, current);
        var fields = current.Split('.');
        var end = original.LastIndexOf('.');
        return fields.Length == 6 && fields.All(f => f.Length is > 0 and <= 32 && f.All(char.IsAsciiHexDigit))
            && end == current.LastIndexOf('.')
            && original.AsSpan(0, end).SequenceEqual(current.AsSpan(0, end));
    }
}
