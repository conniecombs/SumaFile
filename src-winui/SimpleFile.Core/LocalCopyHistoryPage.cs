using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

internal enum HistoryDirection { Older, Newer, Latest }

internal sealed record HistoryPosition(string Epoch, long Through, int Number, bool Pinned, bool HasOlder);

// Page over projected terminal events only. Accepts and later ACKs must
// neither duplicate a receipt nor move it between pages. The projection
// supplies IDs, never permission to undo or redo an operation.
internal sealed record LocalCopyHistoryPage(HistoryPosition Position, IReadOnlyList<Guid> Operations)
{
    internal const int Size = 64;

    internal LocalCopyHistoryPage Navigate(string profile, HistoryDirection direction, long live, CancellationToken ct)
    {
        if (live < Position.Through) throw new InvalidDataException("Transfer history moved backwards.");
        return direction switch
        {
            HistoryDirection.Latest => Latest(profile, Position.Epoch, live, ct),
            HistoryDirection.Newer when Position.Number > 1 =>
                Read(profile, Position.Epoch, Position.Through, Position.Number - 1, true, ct),
            HistoryDirection.Older when Position.HasOlder =>
                Read(profile, Position.Epoch, Position.Through, Position.Number + 1, true, ct),
            _ => throw new InvalidOperationException("The requested history page is unavailable."),
        };
    }

    internal static LocalCopyHistoryPage Latest(string profile, string epoch, long through, CancellationToken ct) =>
        Read(profile, epoch, through, 1, false, ct);

    private static LocalCopyHistoryPage Read(string profile, string epoch, long through, int number,
        bool pinned, CancellationToken ct)
    {
        using var owner = LocalCopyPilot.OpenSharedProfile(profile);
        using var db = new LocalDatabase(Path.Combine(profile, "copy-history.db"), ct, readOnly: true);
        // One SQLite snapshot, including when the projection is empty.
        using var rows = db.Prepare("""
            SELECT page.operation_id, page.state, h.status
            FROM copy_replay_cursor c
            LEFT JOIN (
                SELECT operation_id, sequence, state FROM copy_replay_events
                WHERE phase=2 AND sequence BETWEEN 1 AND ?
                ORDER BY sequence DESC LIMIT ? OFFSET ?
            ) page ON 1
            LEFT JOIN copy_history h ON h.operation_id=page.operation_id
            WHERE c.id=1 AND c.epoch=? AND c.through_sequence>=?
            ORDER BY page.sequence DESC
            """);
        rows.Bind(1, through).Bind(2, Size + 1).Bind(3, checked((number - 1) * Size)).Bind(4, epoch).Bind(5, through);
        if (!rows.Read()) throw new InvalidDataException("The history projection changed. Refresh to reconnect.");
        var ids = new List<Guid>(Size);
        do
        {
            if (rows.String(0) is not { } operation) break;
            if (!Guid.TryParseExact(operation, "N", out var id) || id == Guid.Empty || id.ToString("N") != operation ||
                LocalCopyReplay.Phase(rows.Text(1)) != 2 || rows.Text(1) != rows.String(2) || ids.Contains(id))
                throw new InvalidDataException("The projected transfer history is inconsistent.");
            if (ids.Count == Size)
                return new(new(epoch, through, number, pinned, true), ids);
            ids.Add(id);
        }
        while (rows.Read());
        if (number > 1 && ids.Count == 0) throw new InvalidDataException("The requested history page is empty.");
        return new(new(epoch, through, number, pinned, false), ids);
    }
}
