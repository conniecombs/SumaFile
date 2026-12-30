using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Project one frozen profile scan. ACKs may append changes, but never extend this scan.
/// A cursor belongs to one service epoch. The underlying event and receipt identities survive it.
/// </summary>
internal static class LocalCopyReplay
{
    // Compacted receipts keep their sequence slots. Mirrors retention::MAX_IDENTITIES.
    private const long MaxSequence = TransferStorage.MaxIdentities * 3;

    internal static async Task<long> CatchUpAsync(NamedPipeJsonClient client, string profile, int limit,
        CancellationToken ct = default)
    {
        using var owner = LocalCopyPilot.OpenSharedProfile(profile);
        var scan = await LocalCopyScan.StartAsync(client, limit, ct).ConfigureAwait(false);
        return await ProjectAsync(scan, profile, 0, ct).ConfigureAwait(false);
    }

    internal static async Task<long> CatchUpAsync(LocalCopyScan scan, string profile, CancellationToken ct,
        long verifiedThrough = 0)
    {
        using var owner = LocalCopyPilot.OpenSharedProfile(profile);
        return await ProjectAsync(scan, profile, verifiedThrough, ct).ConfigureAwait(false);
    }

    private static async Task<long> ProjectAsync(LocalCopyScan scan, string profile, long verifiedThrough,
        CancellationToken ct)
    {
        var first = scan.First;

        using var db = new LocalDatabase(Path.Combine(profile, "copy-history.db"), ct);
        db.Execute("""
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS copy_replay_events(
                sequence INTEGER PRIMARY KEY, operation_id TEXT NOT NULL, phase INTEGER NOT NULL,
                state TEXT NOT NULL, UNIQUE(operation_id,phase));
            CREATE TABLE IF NOT EXISTS copy_replay_cursor(
                id INTEGER PRIMARY KEY CHECK(id=1), epoch TEXT NOT NULL, through_sequence INTEGER NOT NULL);
            """);
        LocalCopyPilot.EnsureHistory(db);
        using var projection = new LocalCopyProjection(db);
        var cursor = ReadCursor(db, projection, first, verifiedThrough);

        // The terminal event and its ACK can be arbitrarily many pages apart.
        // Keep only the ACK fields, never the paths or entire pages. A replay
        // from sequence zero is bounded by the catalog's identity limit.
        var outstanding = await CheckPrefixAsync(scan, db, projection, verifiedThrough, cursor, ct).ConfigureAwait(false);
        var after = cursor;
        while (after < first.HighWater)
        {
            var page = await scan.ReadAsync(after, ct).ConfigureAwait(false);

            var earlier = LocalCopyPilot.ValidateTickets(profile, page.Entries, projection.Find, ct);

            using (var transaction = db.Begin())
            {
                projection.RequireCompatibleSchema();
                foreach (var saved in earlier) projection.RequireExisting(saved);
                foreach (var change in page.Entries)
                {
                    RecordChange(db, change);
                    if (change.Receipt is { } receipt)
                    {
                        projection.Write(receipt);
                        outstanding.Add(change.OperationId, new(receipt));
                    }
                    else if (change.State == "acknowledged")
                        outstanding.Remove(change.OperationId);
                }
                if (outstanding.Count == 0) SaveCursor(db, page.Epoch, page.NextSequence);
                transaction.Commit();
            }
            after = page.NextSequence;
        }

        // An ACK already present at this watermark needs no round trip.
        // Never hold a transaction while waiting on the engine. A lost reply
        // leaves the cursor behind the earliest outstanding receipt.
        if (outstanding.Count != 0)
        {
            foreach (var (operation, ack) in outstanding)
            {
                if (ack is { } fresh)
                {
                    await fresh.SendAsync(scan.Client, ct).ConfigureAwait(false);
                    continue;
                }
                // A saved terminal may already have been acknowledged after
                // this watermark. Retry only if the live ticket still needs it.
                var current = await LocalCopyPilot.ReadSnapshotAsync(scan.Client, profile,
                    Guid.ParseExact(operation, "N"), ct).ConfigureAwait(false);
                var receipt = current.Receipt ?? throw new InvalidDataException("Missing saved terminal receipt.");
                projection.RequireExisting(receipt);
                if (!current.Acknowledged)
                    await LocalCopyPilot.AcknowledgeAsync(scan.Client, receipt, ct).ConfigureAwait(false);
            }
            if (cursor == first.HighWater) return cursor;
            using var transaction = db.Begin();
            projection.RequireCompatibleSchema();
            SaveCursor(db, first.Epoch, first.HighWater);
            transaction.Commit();
        }
        return first.HighWater;
    }

    // A cursor can outlive a window. Verify the prefix this attachment
    // hasn't seen, releasing the read snapshot between engine calls.
    private static async Task<Dictionary<string, LocalCopyPilot.ReceiptAck?>> CheckPrefixAsync(LocalCopyScan scan, LocalDatabase db,
        LocalCopyProjection projection, long verifiedThrough, long through, CancellationToken ct)
    {
        var pending = new Dictionary<string, LocalCopyPilot.ReceiptAck?>(StringComparer.Ordinal);
        var after = Math.Max(0, verifiedThrough);
        while (after < through)
        {
            var page = await scan.ReadAsync(after, ct).ConfigureAwait(false);
            var count = (int)Math.Min(through - after, page.Entries.Length);
            using var snapshot = db.BeginRead();
            projection.RequireCompatibleSchema();
            CheckSavedEvents(db, page.Entries, projection.RequireExisting, count, after);
            snapshot.Commit();
            for (var i = 0; i < count; i++)
            {
                var change = page.Entries[i];
                if (change.Receipt is not null) pending.Add(change.OperationId, null);
                else if (change.State == "acknowledged") pending.Remove(change.OperationId);
            }
            after = page.NextSequence;
        }
        return pending;
    }

    private static long ReadCursor(LocalDatabase db, LocalCopyProjection projection, LocalCopyPage first,
        long verifiedThrough)
    {
        using var snapshot = db.BeginRead();
        projection.RequireCompatibleSchema();
        using var cursor = db.Prepare("""
            SELECT through_sequence FROM copy_replay_cursor WHERE id=1 AND epoch=?
                AND through_sequence=(SELECT count(*) FROM copy_replay_events WHERE sequence BETWEEN 1 AND through_sequence)
                AND NOT EXISTS (
                    SELECT 1 FROM copy_replay_events e LEFT JOIN copy_history h ON h.operation_id=e.operation_id
                    WHERE e.phase=2 AND e.sequence<=through_sequence AND (h.operation_id IS NULL OR h.status<>e.state))
            """);
        var through = cursor.Bind(1, first.Epoch).Read() ? cursor.Long(0) : 0;
        if (through < 0 || through > first.HighWater) through = 0;
        // Recheck the available page even on an incremental refresh.
        var known = Math.Min(through, verifiedThrough);
        if (known > 0)
            CheckSavedEvents(db, first.Entries, projection.RequireExisting, (int)Math.Min(known, first.Entries.Length));
        snapshot.Commit();
        return through;
    }

    // Compare a bounded page or, for a stopped installation, the whole
    // projection. Start at the lowest key on page one to catch extra rows.
    internal static int CheckSavedEvents(LocalDatabase db, IReadOnlyList<LocalCopyChange> changes,
        Action<LocalCopyReceipt> requireReceipt, int? covered = null, long after = 0)
    {
        using var rows = db.Prepare("""
            SELECT sequence,operation_id,phase,state,
                typeof(sequence)='integer' AND typeof(phase)='integer'
                AND typeof(operation_id)='text' AND instr(operation_id,char(0))=0
                AND typeof(state)='text' AND instr(state,char(0))=0
            FROM copy_replay_events WHERE sequence>=? ORDER BY sequence LIMIT ?
            """);
        rows.Bind(1, after == 0 ? long.MinValue : after + 1).Bind(2, covered ?? -1);
        var count = 0;
        while (rows.Read())
        {
            if (count >= changes.Count) throw new InvalidDataException("Replay exceeds the engine catalog.");
            var change = changes[count++];
            if (rows.Long(4) != 1 || rows.Long(0) != change.Sequence || rows.Text(1) != change.OperationId ||
                rows.Long(2) != Phase(change.State) || rows.Text(3) != change.State)
                throw new InvalidDataException("Projected events disagree with the engine catalog.");
            if (change.Receipt is { } receipt) requireReceipt(receipt);
        }
        if (covered is { } expected && count != expected)
            throw new InvalidDataException("Incomplete projected events.");
        return count;
    }

    private static void SaveCursor(LocalDatabase db, string epoch, long through)
    {
        using var save = db.Prepare("""
            INSERT INTO copy_replay_cursor(id,epoch,through_sequence) VALUES(1,?,?)
            ON CONFLICT(id) DO UPDATE SET epoch=excluded.epoch, through_sequence=excluded.through_sequence
            WHERE epoch<>excluded.epoch OR through_sequence<excluded.through_sequence
            """);
        save.Bind(1, epoch).Bind(2, through).Run();
    }

    internal static void ValidatePage(LocalCopyPage page, string epoch, long after, long through, int limit)
    {
        if (limit is < 1 or > 64 || after < 0 || through < 0 || page is null || page.Entries is null
            || string.IsNullOrWhiteSpace(page.Epoch) || page.Epoch.Any(char.IsControl)
            || (epoch == "" ? after != 0 || through != 0 : page.Epoch != epoch)
            || page.HighWater < after || page.HighWater > MaxSequence || through != 0 && page.HighWater != through
            || page.Entries.Length != Math.Min(limit, page.HighWater - after)
            || page.NextSequence != after + page.Entries.Length || page.HasMore != (page.NextSequence < page.HighWater))
            throw new InvalidDataException("Incomplete or inconsistent local copy page.");

        var phases = new Dictionary<Guid, int>();
        var sequence = after;
        foreach (var change in page.Entries)
        {
            if (change is null || change.Sequence != ++sequence
                || !Guid.TryParseExact(change.OperationId, "N", out var id) || id == Guid.Empty
                || change.OperationId != id.ToString("N"))
                throw new InvalidDataException("Invalid local copy change identity.");

            var phase = Phase(change.State);
            if (phase > sequence || (phases.TryGetValue(id, out var previous) || after == 0) && previous + 1 != phase)
                throw new InvalidDataException("Out-of-order local copy changes.");
            phases[id] = phase;
            if (phase == 2 && change.Receipt is { } receipt && receipt.Status == change.State)
                LocalCopyPilot.ValidateReceiptShape(id, receipt);
            else if (phase == 2 || change.Receipt is not null)
                throw new InvalidDataException("Missing or unexpected local copy receipt.");
        }
        if (page.ActiveOperations is not { } active) return;
        if (after != 0 || through != 0 || active.Length > 64 || active.Length > page.HighWater)
            throw new InvalidDataException("Unexpected active copy list.");
        var seen = new HashSet<Guid>();
        foreach (var operation in active)
            if (!Guid.TryParseExact(operation, "N", out var id) || id == Guid.Empty || operation != id.ToString("N")
                || !seen.Add(id) || phases.GetValueOrDefault(id) > 1)
                throw new InvalidDataException("Invalid active copy identity.");
        if (!page.HasMore && !seen.SetEquals(phases.Where(entry => entry.Value == 1).Select(entry => entry.Key)))
            throw new InvalidDataException("The active copy list disagrees with its history.");
    }

    internal static int Phase(string state) => state switch
    {
        "accepted" => 1,
        "completed" or "failed" or "needsReview" => 2,
        "acknowledged" => 3,
        _ => throw new InvalidDataException("Unknown local copy change."),
    };

    private static void RecordChange(LocalDatabase db, LocalCopyChange change)
    {
        var phase = Phase(change.State);
        // A terminal change or ACK may follow its predecessor on another page. Verify it
        // inside the page transaction even when another window already committed the page.
        if (phase > 1)
        {
            using var prior = db.Prepare("""
                SELECT 1 FROM copy_replay_events WHERE operation_id=? AND phase=? AND sequence<?
                """);
            if (!prior.Bind(1, change.OperationId).Bind(2, phase - 1).Bind(3, change.Sequence).Read())
                throw new InvalidDataException("Missing prior local copy change.");
        }
        using var insert = db.Prepare("""
            INSERT INTO copy_replay_events(sequence,operation_id,phase,state)
            VALUES(?,?,?,?) ON CONFLICT DO NOTHING
            """);
        insert.Bind(1, change.Sequence).Bind(2, change.OperationId).Bind(3, phase).Bind(4, change.State).Run();
        if (db.Changes != 0) return;
        using var saved = db.Prepare("""
            SELECT 1 FROM copy_replay_events WHERE sequence=? AND operation_id=? AND phase=? AND state=?
            """);
        if (!saved.Bind(1, change.Sequence).Bind(2, change.OperationId).Bind(3, phase).Bind(4, change.State).Read())
            throw new InvalidDataException("A previously recorded local copy change was replaced.");
    }
}
