using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed partial class PilotInstallation
{
    private PilotSelection SealProfiles(PilotSelection state, CancellationToken ct)
    {
        var evidence = state.Evidence.Select((owner, i) =>
            ReadProfile(Profile(state.Members[i]), owner, state.Version, ct)).ToArray();
        return state with { Evidence = evidence };
    }

    private void CheckProfiles(PilotSelection state, CancellationToken ct)
    {
        for (int i = 0; i < state.Evidence.Length; i++)
        {
            var owner = state.Evidence[i];
            if (ReadProfile(Profile(state.Members[i]), owner, state.Version, ct) != owner)
                throw new InvalidDataException("A profile changed while fenced.");
        }
    }

    private const long SnapshotBudget = 128L * 1024 * 1024;

    private static string CatalogDigest(string profile)
    {
        using var file = FileRevision.OpenOrdinaryFile(Path.Combine(profile, "transfer-queue", "copy-index.db"));
        if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || file.Length > SnapshotBudget)
            throw new InvalidDataException("Unsupported catalog file.");
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static LocalDatabase OpenSnapshot(string path, FileStream file, CancellationToken ct)
    {
        Span<byte> header = stackalloc byte[20];
        file.ReadExactly(header);
        file.Position = 0;
        if (!header[..16].SequenceEqual("SQLite format 3\0"u8) || header[18] != 1 || header[19] != 1)
            throw new InvalidDataException("Unrecognized or uncheckpointed database.");
        return new LocalDatabase(path, ct, readOnly: true);
    }

    private static PilotEvidence ReadProfile(string profile, PilotEvidence owner, int selectionVersion, CancellationToken ct,
        Dictionary<string, LocalCopyReceipt>? receipts = null, string? liveCatalog = null)
    {
        var queue = Path.Combine(profile, "transfer-queue");
        using var pin = FileRevision.HoldCopyFolder(queue);
        var files = CheckpointedQueue(profile, queue);
        var tickets = files.ToHashSet(StringComparer.Ordinal);
        var identities = new List<string>();
        var stamps = new List<string> { "explorer." + owner.ExplorerFence };
        long remaining = SnapshotBudget;
        var history = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        Dictionary<string, PilotPreservedCopy>? reviews = null;
        var locations = new PilotMoveLocations(profile);
        var kept = new Dictionary<string, string>(StringComparer.Ordinal);
        int catalog = 0, minTicket = 0, maxTicket = 0;
        long jobs = -1;
        // Read the history ledger before its tickets, but preserve the original
        // ordinal digest order so earlier sealed snapshots still verify.
        var queueStamps = new string[files.Length];
        foreach (var (index, path) in files.Index().OrderByDescending(item => Path.GetFileName(item.Item) == "copy-index.db"))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            using var file = FileRevision.OpenOrdinaryFile(path);
            if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || (remaining -= file.Length) < 0)
                throw new InvalidDataException("Unsupported ticket file.");
            if (name == "copy-index.db")
            {
                using var db = OpenSnapshot(path, file, ct);
                var version = db.Scalar("PRAGMA user_version");
                jobs = db.Scalar("SELECT jobs FROM profile WHERE id=1");
                if (version is < 1 or > 8 || jobs is < 0 or > 4096 ||
                    db.Scalar("SELECT high_water FROM profile WHERE id=1") != owner.CatalogWatermark ||
                    db.Scalar("SELECT version FROM profile WHERE id=1") != owner.AdmissionVersion ||
                    db.Scalar("SELECT frozen FROM profile WHERE id=1") != 1)
                    throw new InvalidDataException("Catalog and engine watermarks differ.");
                catalog = (int)version;
                reviews = PilotPreservedCopy.Read(db, catalog, selectionVersion, receipts);
                // Preservation adds four to the existing history/retention format.
                CheckLedger(db, catalog > 4 ? catalog - 4 : catalog, history, receipts, locations);
            }
            // Rust leaves the zero-byte lease name behind. A live exclusive
            // lease would have refused the read handle above.
            else if (name.EndsWith(".busy", StringComparison.Ordinal) && file.Length == 0 &&
                Guid.TryParseExact(name[..^5], "N", out var lease) && name == $"{lease:N}.busy" &&
                tickets.Contains(Path.ChangeExtension(path, ".queue"))) { }
            else if (name.EndsWith(".queue", StringComparison.Ordinal) &&
                Guid.TryParseExact(name[..^6], "N", out var id) && name == $"{id:N}.queue")
            {
                using var db = OpenSnapshot(path, file, ct);
                var version = db.Scalar("PRAGMA user_version");
                var operation = id.ToString("N");
                if (selectionVersion < PilotSelection.MinimumVersion(version))
                    throw new InvalidDataException("Unknown ticket layout.");
                LocalCopyReceipt? receipt = null;
                if (receipts is not null)
                {
                    // Bind the replay result to this pinned ticket before hashing it.
                    // This also checks that a move cannot masquerade as a copy.
                    if (!receipts.TryGetValue(operation, out receipt))
                        throw new InvalidDataException("Missing terminal receipt.");
                    LocalCopyPilot.ValidateReceipt(profile, id, receipt, ct);
                }
                else if (!LocalCopyPilot.ReadProposal(profile, id, ct).Accepted)
                    throw new InvalidDataException("Unknown or pending ticket.");
                history.Remove(operation, out var actions);
                if (reviews is not null && reviews.Remove(operation, out var review))
                {
                    if (actions is not null) throw new InvalidDataException("Unexpected history for an interrupted copy.");
                    var publication = review.CheckTicket(db, version, profile, operation, receipt);
                    if (publication is not null) stamps.Add(publication.Seal(profile, id, ref remaining, ct));
                }
                PilotExchangeSnapshot.State? pair = null;
                if (version is 9 or 10)
                {
                    pair = PilotExchangeSnapshot.Read(db, actions ?? [], receipt, verifiedMove: version == 10);
                    if (pair is { Undone: false })
                        kept.Add(version == 10 ? $"move-{operation}.kept" : $"replace-{operation}.kept", pair.Original);
                }
                if (version == 11)
                    PilotFolderSnapshot.Check(db, profile, id, actions, receipt, ct);
                if (selectionVersion >= PilotSelection.VerifiedMoves)
                    locations.Record(db, id, version, pair, actions);
                // v7 has no retained object. The v10 Redo copy stays
                // beside its destination, outside this profile.
                if (version is not (7 or 10) && actions is not null && actions.Count % 2 == 1)
                    kept.Add($"undo-{operation}.kept", actions[^1]);
                minTicket = minTicket == 0 ? (int)version : Math.Min(minTicket, (int)version);
                maxTicket = Math.Max(maxTicket, (int)version);
                identities.Add(operation);
            }
            else throw new InvalidDataException("Unclassified queue entry.");
            var digest = Convert.ToHexString(SHA256.HashData(file));
            if (name == "copy-index.db" && liveCatalog is not null && liveCatalog != digest)
                throw new InvalidDataException("The catalog changed during replay.");
            queueStamps[index] = name + "." + digest;
        }
        stamps.AddRange(queueStamps);
        if (reviews is not { Count: 0 } || history.Count != 0 || jobs != identities.Count ||
            Fingerprint(identities) != owner.AcceptedSet)
            throw new InvalidDataException("Captured work does not match the queue.");
        locations.Seal(stamps, ref remaining, ct);
        SealRetainedFiles(profile, kept, stamps, ref remaining, ct);
        SealPassiveState(profile, catalog > 1 || maxTicket >= 5, receipts, stamps, ref remaining, ct);
        var work = Fingerprint(stamps);
        if (receipts is not null)
            return owner with { WorkDigest = work, CatalogVersion = catalog, MinTicketVersion = minTicket,
                MaxTicketVersion = maxTicket };
        if (work != owner.WorkDigest || catalog != owner.CatalogVersion ||
            minTicket != owner.MinTicketVersion || maxTicket != owner.MaxTicketVersion)
            throw new InvalidDataException("Profile changed after drain.");
        using var marker = FileRevision.OpenOrdinaryFile(Path.Combine(profile, "local-copy.owner"));
        if (!FileRevision.IsPlainInventoryFile(marker.SafeFileHandle) || marker.Length > remaining)
            throw new InvalidDataException("Unsupported owner file.");
        stamps.Add("local-copy.owner." + Convert.ToHexString(SHA256.HashData(marker)));
        return owner with { StateDigest = Fingerprint(stamps) };
    }

    private static string[] CheckpointedQueue(string profile, string queue)
    {
        var files = Directory.EnumerateFileSystemEntries(queue).Take(8194).Order(StringComparer.Ordinal).ToArray();
        if (files.Length > 8193) throw new InvalidDataException("Unbounded queue.");
        // Opening a WAL database can create shared memory even with a read-only
        // connection. Require a clean checkpoint before opening any database.
        if (files.Any(path => path.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("-journal", StringComparison.OrdinalIgnoreCase)) ||
            Directory.EnumerateFileSystemEntries(profile, "copy-history.db-*").Any() ||
            Directory.EnumerateFileSystemEntries(profile, "metadata.db-*").Any())
            throw new InvalidDataException("A database checkpoint is incomplete.");
        return files;
    }

    private static void SealRetainedFiles(string profile, Dictionary<string, string> kept,
        List<string> stamps, ref long remaining, CancellationToken ct)
    {
        var held = Directory.EnumerateFileSystemEntries(profile, "*.kept").Take(kept.Count + 1)
            .Order(StringComparer.Ordinal).ToArray();
        if (held.Length != kept.Count) throw new InvalidDataException("Missing or orphaned history files.");
        foreach (var path in held)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            using var file = FileRevision.OpenOrdinaryFile(path);
            if (!kept.TryGetValue(name, out var revision) || FileRevision.ViewerVersion(file) != revision ||
                !FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || (remaining -= file.Length) < 0)
                throw new InvalidDataException("Unverified retained history file.");
            stamps.Add(name + "." + revision + "." + Convert.ToHexString(SHA256.HashData(file)));
        }
    }

    private static void SealPassiveState(string profile, bool requireProjection,
        Dictionary<string, LocalCopyReceipt>? receipts, List<string> stamps, ref long remaining, CancellationToken ct)
    {
        // Preserve passive user state. No recovery, projection, schema writes
        // or backup restoration are permitted while testing a generation.
        var hasWorkspace = false;
        var readableWorkspace = false;
        foreach (var name in new[] { "copy-history.db", PilotWorkspaceCheckpoint.FileName,
            PilotWorkspaceCheckpoint.BackupFileName, "metadata.db" })
        {
            var path = Path.Combine(profile, name);
            try { _ = File.GetAttributes(path); }
            catch (FileNotFoundException) when (name != "copy-history.db" || !requireProjection) { continue; }
            using var file = FileRevision.OpenOrdinaryFile(path);
            if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || (remaining -= file.Length) < 0)
                throw new InvalidDataException("Unsupported state file.");
            if (name == "copy-history.db" && requireProjection && receipts is not null)
            {
                using var db = OpenSnapshot(path, file, ct);
                CheckProjection(db, receipts);
            }
            if (name == "metadata.db") PilotSettingsCheckpoint.Verify(path, ct);
            if (name is PilotWorkspaceCheckpoint.FileName or PilotWorkspaceCheckpoint.BackupFileName)
            {
                hasWorkspace = true;
                readableWorkspace |= PilotWorkspaceCheckpoint.CanReadForTrial(profile, file,
                    name == PilotWorkspaceCheckpoint.BackupFileName);
            }
            stamps.Add(name + "." + Convert.ToHexString(SHA256.HashData(file)));
        }
        if (hasWorkspace && !readableWorkspace)
            throw new InvalidDataException("Cannot read either saved workspace.");
    }

    private static void CheckProjection(LocalDatabase db, Dictionary<string, LocalCopyReceipt> receipts)
    {
        if (db.Scalar("SELECT count(*) FROM copy_history") != receipts.Count)
            throw new InvalidDataException("The projection contains an unexpected or missing receipt.");
        using var row = db.Prepare("""
            SELECT 1 FROM copy_history WHERE receipt_id=? AND operation_id=? AND attempt_id=? AND intent_digest=?
              AND status=? AND source=? AND destination=? AND revision IS ? AND source_revision=?
              AND sequence=? AND reason=? AND undo_eligible=?
            """);
        foreach (var r in receipts.Values)
        {
            row.Bind(1, r.ReceiptId).Bind(2, r.OperationId).Bind(3, r.AttemptId).Bind(4, r.IntentDigest)
                .Bind(5, r.Status).Bind(6, r.Source).Bind(7, r.Destination).Bind(8, r.Revision)
                .Bind(9, r.SourceRevision).Bind(10, r.Sequence).Bind(11, r.Reason).Bind(12, r.UndoEligible ? 1 : 0);
            if (!row.Read() || row.Read()) throw new InvalidDataException("Missing or conflicting projected receipt.");
            row.Reset();
        }
    }

    private static void CheckLedger(LocalDatabase db, int version, Dictionary<string, List<string>> history,
        Dictionary<string, LocalCopyReceipt>? receipts, PilotMoveLocations locations)
    {
        // The live engine verifies the original checksum even for retained
        // bodies. Count those exact rows without relying on SQLite JSON1.
        int retained = 0;
        using var changes = db.Prepare("SELECT body,operation,seq FROM changes WHERE phase=2");
        while (changes.Read())
        {
            locations.SetOrder(changes.Text(1), changes.Long(2));
            using var json = JsonDocument.Parse(changes.Text(0));
            if (json.RootElement.TryGetProperty("retained", out _)) retained++;
        }
        var compacted = db.Scalar("SELECT count(*) FROM pragma_table_info('profile') WHERE name='compacted'");
        if (version >= 3 ? compacted != 1 || retained == 0 || db.Scalar("SELECT compacted FROM profile WHERE id=1") != retained
                         : compacted != 0 || retained != 0)
            throw new InvalidDataException("Incompatible retention ledger.");

        var tables = db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('history_heads','history_actions')");
        if (version is 1 or 3)
        {
            if (tables != 0) throw new InvalidDataException("Unexpected history ledger.");
            return;
        }
        if (tables != 2 || db.Scalar("SELECT count(*) FROM history_heads") is < 1 or > 4096 ||
            db.Scalar("""
                SELECT EXISTS(SELECT 1 FROM history_heads h LEFT JOIN history_actions a
                ON a.operation=h.operation AND a.version=h.version
                WHERE h.pending IS NOT 0 OR h.version NOT BETWEEN 1 AND 64 OR a.checksum IS NOT h.checksum
                OR (SELECT count(*) FROM history_actions WHERE operation=h.operation)<>h.version)
                """) != 0)
            throw new InvalidDataException("Incomplete history transition.");
        using var rows = db.Prepare("""
            SELECT a.operation,a.id,a.version,a.digest,a.revision,a.checksum,h.version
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
            if (step != (operation == last ? previous + 1 : 1) || step > rows.Long(6) ||
                !Guid.TryParseExact(command, "N", out var id) || command != id.ToString("N") || revision is null)
                throw new InvalidDataException("Incomplete history action.");
            previous = step;
            last = operation;
            if (receipts is not null)
            {
                if (!receipts.TryGetValue(operation, out var r) || !r.UndoEligible || r.Revision is null ||
                    rows.Text(3) != r.IntentDigest || !(r.Reason == "moved"
                        ? LocalCopyPilot.SameMovedFile(r.Revision, revision)
                        : SamePublication(r.Revision, revision)))
                    throw new InvalidDataException("History no longer matches the publication.");
                var checksum = LocalCopyPilot.Checksum("copy-history-v1", r.ReceiptId, r.IntentDigest, command,
                    step.ToString(System.Globalization.CultureInfo.InvariantCulture), revision);
                if (rows.Text(5) != checksum)
                    throw new InvalidDataException("Invalid history action checksum.");
            }
            if (step == 1) history.Add(operation, []);
            history[operation].Add(revision);
        }
    }

    // A rename may advance ChangeTime but cannot change any other field.
    private static bool SamePublication(string original, string current)
    {
        var fields = current.Split('.');
        var end = original.LastIndexOf('.');
        return fields.Length == 6 && fields.All(f => f.Length is > 0 and <= 32 && f.All(char.IsAsciiHexDigit))
            && end == current.LastIndexOf('.')
            && original.AsSpan(0, end).SequenceEqual(current.AsSpan(0, end));
    }
}
