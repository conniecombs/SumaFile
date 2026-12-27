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
    private const long MaxSequence = 16_384 * 3;

    internal static async Task<long> CatchUpAsync(NamedPipeJsonClient client, string profile, int limit,
        CancellationToken ct = default)
    {
        if (limit is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(limit));
        using var owner = LocalCopyPilot.OpenSharedProfile(profile);
        var first = await client.GetLocalCopyPageAsync("", 0, 0, limit, ct).ConfigureAwait(false);
        ValidatePage(first, "", 0, 0, limit);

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
        long after = 0;
        using (var cursor = db.Prepare("""
            SELECT through_sequence FROM copy_replay_cursor WHERE id=1 AND epoch=?
                AND through_sequence=(SELECT count(*) FROM copy_replay_events WHERE sequence BETWEEN 1 AND through_sequence)
                AND NOT EXISTS (
                    SELECT 1 FROM copy_replay_events e LEFT JOIN copy_history h ON h.operation_id=e.operation_id
                    WHERE e.phase=2 AND e.sequence<=through_sequence AND (h.operation_id IS NULL OR h.status<>e.state))
            """))
        {
            if (cursor.Bind(1, first.Epoch).Read() && cursor.Long(0) >= 0 && cursor.Long(0) <= first.HighWater)
                after = cursor.Long(0);
        }

        // The terminal event and its ACK can be arbitrarily many pages apart.
        // Keep only the ACK fields, never the paths or entire pages. A replay
        // from sequence zero is bounded by the catalog's identity limit.
        var outstanding = new Dictionary<string, LocalCopyPilot.ReceiptAck>(StringComparer.Ordinal);
        while (after < first.HighWater)
        {
            var page = first;
            if (after != 0)
            {
                page = await client.GetLocalCopyPageAsync(first.Epoch, after, first.HighWater, limit, ct)
                    .ConfigureAwait(false);
                ValidatePage(page, first.Epoch, after, first.HighWater, limit);
            }

            foreach (var change in page.Entries)
                LocalCopyPilot.ValidateChange(profile, change, ct);

            using (var transaction = db.Begin())
            {
                foreach (var change in page.Entries)
                {
                    RecordChange(db, change);
                    if (change.Receipt is { } receipt)
                    {
                        LocalCopyPilot.Project(db, receipt);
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
            foreach (var ack in outstanding.Values)
                await ack.SendAsync(client, ct).ConfigureAwait(false);
            SaveCursor(db, first.Epoch, first.HighWater);
        }
        return first.HighWater;
    }

    private static void SaveCursor(LocalDatabase db, string epoch, long through)
    {
        using var save = db.Prepare("""
            INSERT INTO copy_replay_cursor VALUES(1,?,?)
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

    // The caller has already checked the initial page and its epoch. Older
    // peers omit the active list, so replay only to that original watermark.
    internal static async Task<Guid[]> ActiveAsync(NamedPipeJsonClient client, LocalCopyPage first, CancellationToken ct)
    {
        if (first.ActiveOperations is { } live) return live.Select(id => Guid.ParseExact(id, "N")).ToArray();
        var states = new Dictionary<string, int>(StringComparer.Ordinal);
        var page = first;
        while (true)
        {
            foreach (var change in page.Entries)
            {
                var phase = Phase(change.State);
                if (phase != states.GetValueOrDefault(change.OperationId) + 1)
                    throw new InvalidDataException("The copy history is inconsistent.");
                states[change.OperationId] = phase;
            }
            if (!page.HasMore) break;
            var after = page.NextSequence;
            page = await client.GetLocalCopyPageAsync(first.Epoch, after, first.HighWater, 64, ct).ConfigureAwait(false);
            ValidatePage(page, first.Epoch, after, first.HighWater, 64);
        }
        var active = states.Where(entry => entry.Value == 1).Select(entry => Guid.ParseExact(entry.Key, "N")).ToArray();
        if (active.Length > 64) throw new InvalidDataException("Too many outstanding copies.");
        Array.Reverse(active);
        return active;
    }

    private static int Phase(string state) => state switch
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
            INSERT INTO copy_replay_events VALUES(?,?,?,?) ON CONFLICT DO NOTHING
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
