using System.Security.Cryptography;
using System.Text;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// One create-only copy in an isolated profile. The client writes only the proposal.
/// The service takes the same queue lease to accept it and record its terminal result.
/// </summary>
internal static class LocalCopyPilot
{
    private const string SharedMarker = "shared-v1";

    internal static Guid Reserve(string profile, string source, string destination) =>
        Reserve(profile, source, destination, shared: false);

    internal static Guid ReserveShared(string profile, string source, string destination)
    {
        RequireProfile(profile);
        using var registration = PilotInstallation.Enter(profile);
        return Reserve(profile, source, destination, shared: true);
    }

    internal static void CreateSharedProfile(string profile)
    {
        RequireProfile(profile);
        using var owner = CreateOwner(profile, SharedMarker);
        // Only the service initializing this new profile may consume the marker.
        using var initial = new FileStream(Path.Combine(profile, "local-copy.new"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        initial.Flush(flushToDisk: true);
    }

    private static FileStream CreateOwner(string profile, string marker)
    {
        if (Directory.EnumerateFileSystemEntries(profile).Any())
            throw new IOException("The copy pilot requires a fresh profile.");
        var folder = Directory.CreateDirectory(Path.Combine(profile, "transfer-queue"));
        SyncPaths.RequireDirectory(folder.FullName);
        var owner = new FileStream(Path.Combine(profile, "local-copy.owner"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        try
        {
            if (Directory.EnumerateFileSystemEntries(folder.FullName).Any())
                throw new IOException("Another transfer already owns this queue.");
            owner.Write(Encoding.ASCII.GetBytes(marker));
            owner.Flush(flushToDisk: true);
            return owner;
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    internal static FileStream OpenSharedProfile(string profile)
    {
        RequireProfile(profile);
        SyncPaths.RequireDirectory(Path.Combine(profile, "transfer-queue"));
        var path = Path.Combine(profile, "local-copy.owner");
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("The copy profile marker must be an ordinary file.");
        var owner = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        try
        {
            if (owner.Length is not (9 or 74))
                throw new InvalidDataException("Expected a shared local copy profile.");
            Span<byte> marker = stackalloc byte[(int)owner.Length];
            owner.ReadExactly(marker);
            if (!marker.SequenceEqual(Encoding.ASCII.GetBytes(SharedMarker)) &&
                !(marker.Length == 74 && marker.StartsWith("engine-v1:"u8)
                  && marker[10..].IndexOfAnyExcept("0123456789abcdef"u8) < 0))
                throw new InvalidDataException("Expected a shared local copy profile.");
            return owner;
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    private static Guid Reserve(string profile, string source, string destination, bool shared)
    {
        RequireScope(profile, source, destination);
        SyncPaths.RequireDirectory(Path.GetDirectoryName(source)!);
        SyncPaths.RequireDirectory(Path.GetDirectoryName(destination)!);
        using var input = FileRevision.OpenOrdinaryFile(source);
        var id = Guid.NewGuid();
        var operation = id.ToString("N");
        var prefix = new TransferQueueStore(profile).TicketPrefix(id);
        // A single-ticket profile remains bound to its original GUID, even after a crash.
        using var owner = shared ? OpenSharedProfile(profile) : CreateOwner(profile, operation);
        using var lease = TransferTicket.AcquireLease(prefix);
        var path = prefix + ".queue";
        CreateProposal(path, operation, source, destination);
        return id;
    }

    internal static void CreateProposal(string path, string operation, string source, string destination)
    {
        using var pin = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite);
        using var db = new LocalDatabase(path);
        db.Execute("PRAGMA synchronous=FULL;");
        using var transaction = db.Begin();
        // There is never a version of this job that a legacy Claim can resume or forget.
        db.Execute("""
            PRAGMA user_version=4;
            CREATE TABLE proposal(
                id TEXT PRIMARY KEY, source TEXT NOT NULL, destination TEXT NOT NULL,
                checksum TEXT NOT NULL, accepted INTEGER NOT NULL DEFAULT 0);
            """);
        using var insert = db.Prepare("INSERT INTO proposal(id,source,destination,checksum) VALUES(?,?,?,?)");
        insert.Bind(1, operation).Bind(2, source).Bind(3, destination)
            .Bind(4, Checksum(operation, source, destination)).Run();
        transaction.Commit();
    }

    internal static async Task<LocalCopyReceipt> SubmitAsync(NamedPipeJsonClient client, string profile, Guid id,
        CancellationToken ct = default)
    {
        var proposal = ReadProposal(profile, id, ct);
        var receipt = await client.SubmitLocalCopyAsync(id.ToString("N"), proposal.Source, proposal.Destination, ct)
            .ConfigureAwait(false);
        return await ProjectAndAcknowledgeAsync(client, profile, id, receipt, ct).ConfigureAwait(false);
    }

    internal static async Task<LocalCopyReceipt> GetReceiptAsync(NamedPipeJsonClient client, string profile, Guid id,
        CancellationToken ct = default)
    {
        var snapshot = await ReadSnapshotAsync(client, profile, id, ct).ConfigureAwait(false);
        // A read-only snapshot never attempts recovery. Only an explicit request
        // for a receipt may settle an abandoned acceptance under the ticket lease.
        var receipt = snapshot.Receipt ??
            await client.GetLocalCopyReceiptAsync(id.ToString("N"), ct).ConfigureAwait(false);
        return await ProjectAndAcknowledgeAsync(client, profile, id, receipt, ct).ConfigureAwait(false);
    }

    internal static async Task<LocalCopySnapshot> ReadSnapshotAsync(NamedPipeJsonClient client, string profile,
        Guid id, CancellationToken ct, LocalCopySnapshot? previous = null)
    {
        var snapshot = await client.GetLocalCopySnapshotAsync(id.ToString("N"), ct).ConfigureAwait(false);
        ValidateSnapshot(id, snapshot, previous);
        if (snapshot.Receipt is { } receipt) ValidateReceipt(profile, id, receipt, ct);
        return snapshot;
    }

    internal static void ValidateSnapshot(Guid id, LocalCopySnapshot snapshot, LocalCopySnapshot? previous)
    {
        if (snapshot.OperationId != id.ToString("N") || string.IsNullOrWhiteSpace(snapshot.Epoch)
            || previous is not null && (previous.OperationId != snapshot.OperationId || previous.Epoch != snapshot.Epoch
                || previous.HighWater > snapshot.HighWater || previous.Receipt is not null && previous.Receipt != snapshot.Receipt))
            throw new InvalidDataException("This copy snapshot needs a fresh session.");
        var complete = (snapshot.HighWater, snapshot.State, snapshot.ReceiptCount, snapshot.Acknowledged) switch
        {
            (0, "proposed", 0, false) or (1, "accepted", 0, false) => snapshot.Receipt is null,
            (2, _, 1, false) or (3, _, 1, true) => snapshot.Receipt is { Sequence: 2 } receipt
                && receipt.OperationId == snapshot.OperationId && receipt.Status == snapshot.State,
            _ => false,
        };
        if (!complete) throw new InvalidDataException("Incomplete or inconsistent local copy snapshot.");
    }

    private static async Task<LocalCopyReceipt> ProjectAndAcknowledgeAsync(NamedPipeJsonClient client, string profile,
        Guid id, LocalCopyReceipt receipt, CancellationToken ct)
    {
        // Close the projection transaction before sending the ACK. If the reply is
        // lost, another window can safely apply this same complete one-item receipt.
        Project(profile, id, receipt, ct);
        await AcknowledgeAsync(client, receipt, ct).ConfigureAwait(false);
        return receipt;
    }

    internal static async Task AcknowledgeAsync(NamedPipeJsonClient client, LocalCopyReceipt receipt, CancellationToken ct)
    {
        if (!await client.AcknowledgeLocalCopyAsync(receipt.OperationId, receipt.ReceiptId,
                receipt.IntentDigest, receipt.Sequence, ct).ConfigureAwait(false))
            throw new InvalidDataException("The service did not acknowledge the local copy receipt.");
    }

    private static string Checksum(params string[] fields) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', fields))));

    internal static void RequireProfile(string profile)
    {
        if (FileCollection.OrdinaryPath(profile) != profile || profile.StartsWith(@"\\", StringComparison.Ordinal)
            || Path.GetFileName(profile) != "profile")
            throw new InvalidDataException("Expected an isolated local copy profile.");
        var drive = new System.IO.DriveInfo(Path.GetPathRoot(profile)!);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
            throw new InvalidDataException("The local copy pilot requires a fixed NTFS drive.");
        SyncPaths.VerifyRoot(profile);
    }

    private static void RequireScope(string profile, string source, string destination)
    {
        RequireProfile(profile);
        var root = Path.GetDirectoryName(profile)!;
        var name = Path.GetFileName(source);
        if (!SyncPaths.ValidPart(name) || source != Path.Combine(root, "input", name)
            || destination != Path.Combine(root, "output", name))
            throw new InvalidDataException("The local copy must use the same file name in the input and output folders.");
    }

    internal static (string Source, string Destination, bool Accepted) ReadProposal(string profile, Guid id, CancellationToken ct)
    {
        RequireProfile(profile);
        var prefix = new TransferQueueStore(profile).TicketPrefix(id);
        SyncPaths.RequireDirectory(Path.GetDirectoryName(prefix)!);
        using var db = new LocalDatabase(prefix + ".queue", ct, readOnly: true);
        if (db.Scalar("PRAGMA user_version") != 4)
            throw new InvalidDataException("This queue record is not a local copy proposal.");
        using var query = db.Prepare("SELECT id,source,destination,checksum,accepted FROM proposal");
        var operation = id.ToString("N");
        if (!query.Read() || query.Text(0) != operation)
            throw new InvalidDataException("Missing or mismatched local copy proposal.");
        var source = query.Text(1);
        var destination = query.Text(2);
        var accepted = query.Int(4);
        if (accepted is not (0 or 1) || query.Text(3) != Checksum(operation, source, destination) || query.Read())
            throw new InvalidDataException("The local copy proposal is inconsistent.");
        RequireScope(profile, source, destination);
        return (source, destination, accepted == 1);
    }

    internal static void ValidateReceiptShape(Guid id, LocalCopyReceipt receipt)
    {
        var operation = id.ToString("N");
        if (id == Guid.Empty || receipt.OperationId != operation || receipt.AttemptId != operation + "-1"
            || receipt.ReceiptId != operation + "-1-terminal" || receipt.Sequence != 2
            || string.IsNullOrWhiteSpace(receipt.Source) || string.IsNullOrWhiteSpace(receipt.Destination)
            || string.IsNullOrWhiteSpace(receipt.SourceRevision) || receipt.IntentDigest is not { Length: 64 }
            || !receipt.IntentDigest.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("The receipt does not match the accepted local copy.");
        var valid = (receipt.Status, receipt.Reason, receipt.UndoEligible) switch
        {
            ("completed", "published", true) => !string.IsNullOrWhiteSpace(receipt.Revision),
            ("failed", "destinationExists" or "cancelledBeforeStart", false) => receipt.Revision is null,
            ("needsReview", "interrupted" or "inspectionFailed" or "ownershipUncertain", false) => receipt.Revision is null,
            _ => false,
        };
        if (!valid)
            throw new InvalidDataException("Invalid local copy outcome or Undo revision.");
    }

    internal static void ValidateChange(string profile, LocalCopyChange change, CancellationToken ct)
    {
        var id = Guid.ParseExact(change.OperationId, "N");
        if (change.Receipt is { } receipt)
            ValidateReceipt(profile, id, receipt, ct);
        else if (!ReadProposal(profile, id, ct).Accepted)
            throw new InvalidDataException("A profile change refers to an unaccepted local copy.");
    }

    private static void ValidateReceipt(string profile, Guid id, LocalCopyReceipt receipt, CancellationToken ct)
    {
        ValidateReceiptShape(id, receipt);
        var proposal = ReadProposal(profile, id, ct);
        var digest = Checksum("local-copy-v1:create-only:staged:flush", profile,
            Checksum(receipt.OperationId, proposal.Source, proposal.Destination), receipt.SourceRevision);
        if (!proposal.Accepted || receipt.Source != proposal.Source || receipt.Destination != proposal.Destination
            || receipt.IntentDigest != digest)
            throw new InvalidDataException("The receipt does not match the accepted local copy.");
    }

    internal static void Project(string profile, Guid id, LocalCopyReceipt receipt, CancellationToken ct)
    {
        ValidateReceipt(profile, id, receipt, ct);
        // Apply the receipt key and the original Undo revision in one transaction.
        // Replaying an old receipt must never adopt a replacement at the same path.
        using var db = new LocalDatabase(Path.Combine(profile, "copy-history.db"), ct);
        db.Execute("PRAGMA synchronous=FULL;");
        using var transaction = db.Begin();
        Project(db, receipt);
        transaction.Commit();
    }

    internal static void EnsureHistory(LocalDatabase db) =>
        db.Execute("""
            CREATE TABLE IF NOT EXISTS copy_history(
                receipt_id TEXT PRIMARY KEY, operation_id TEXT NOT NULL UNIQUE, attempt_id TEXT NOT NULL,
                intent_digest TEXT NOT NULL, status TEXT NOT NULL, source TEXT NOT NULL,
                destination TEXT NOT NULL, revision TEXT, source_revision TEXT NOT NULL,
                sequence INTEGER NOT NULL, reason TEXT NOT NULL, undo_eligible INTEGER NOT NULL);
            """);

    // The caller owns the transaction so replay can commit a complete page at once.
    internal static void Project(LocalDatabase db, LocalCopyReceipt receipt)
    {
        EnsureHistory(db);
        using var insert = db.Prepare("INSERT INTO copy_history VALUES(?,?,?,?,?,?,?,?,?,?,?,?) ON CONFLICT(receipt_id) DO NOTHING");
        insert.Bind(1, receipt.ReceiptId).Bind(2, receipt.OperationId).Bind(3, receipt.AttemptId).Bind(4, receipt.IntentDigest)
            .Bind(5, receipt.Status).Bind(6, receipt.Source).Bind(7, receipt.Destination).Bind(8, receipt.Revision)
            .Bind(9, receipt.SourceRevision).Bind(10, receipt.Sequence).Bind(11, receipt.Reason)
            .Bind(12, receipt.UndoEligible ? 1 : 0).Run();
        if (db.Changes == 0)
        {
            using var prior = db.Prepare("""
                SELECT operation_id,attempt_id,intent_digest,status,source,destination,revision,
                       source_revision,sequence,reason,undo_eligible
                FROM copy_history WHERE receipt_id=?
                """);
            if (!prior.Bind(1, receipt.ReceiptId).Read() || prior.Text(0) != receipt.OperationId || prior.Text(1) != receipt.AttemptId
                || prior.Text(2) != receipt.IntentDigest || prior.Text(3) != receipt.Status || prior.Text(4) != receipt.Source
                || prior.Text(5) != receipt.Destination || prior.String(6) != receipt.Revision
                || prior.Text(7) != receipt.SourceRevision || prior.Long(8) != receipt.Sequence
                || prior.Text(9) != receipt.Reason || prior.Int(10) != (receipt.UndoEligible ? 1 : 0))
                throw new InvalidDataException("The receipt conflicts with a previously recorded copy.");
        }
    }

    // Rehydrate only a projected, still-owned destination. The returned result
    // carries the original revision so UndoStack also rechecks it at use time.
    internal static TransferResult? UndoCandidate(string profile, Guid id, LocalCopyReceipt receipt, CancellationToken ct)
    {
        if (!HasProjectedCopy(profile, id, receipt, ct) || FileRevision.Read(receipt.Destination) != receipt.Revision)
            return null;
        return new TransferResult
        {
            Source = receipt.Source,
            Destination = receipt.Destination,
            Revision = receipt.Revision,
        };
    }

    internal static bool HasProjectedCopy(string profile, Guid id, LocalCopyReceipt receipt, CancellationToken ct)
    {
        ValidateReceipt(profile, id, receipt, ct);
        if (!receipt.UndoEligible) return false;
        using var db = new LocalDatabase(Path.Combine(profile, "copy-history.db"), ct, readOnly: true);
        using var query = db.Prepare("""
            SELECT 1 FROM copy_history WHERE receipt_id=? AND operation_id=? AND attempt_id=? AND intent_digest=?
                AND source=? AND destination=? AND revision=? AND source_revision=? AND sequence=2
                AND status='completed' AND reason='published' AND undo_eligible=1
            """);
        return query.Bind(1, receipt.ReceiptId).Bind(2, receipt.OperationId).Bind(3, receipt.AttemptId)
                .Bind(4, receipt.IntentDigest).Bind(5, receipt.Source).Bind(6, receipt.Destination)
                .Bind(7, receipt.Revision).Bind(8, receipt.SourceRevision).Read();
    }
}
