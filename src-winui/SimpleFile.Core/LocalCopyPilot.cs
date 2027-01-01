using System.Security.Cryptography;
using System.Text;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// One reviewed transfer in an isolated profile. The client writes only the proposal.
/// The service takes the same queue lease to accept it and record its terminal result.
/// </summary>
internal static partial class LocalCopyPilot
{
    private const string SharedMarker = "shared-v1";

    internal static Guid Reserve(string profile, string source, string destination) =>
        Reserve(profile, source, destination, shared: false);

    internal sealed record SkipChoice(string CommandId, string SourceRevision, string DestinationRevision)
    {
        internal string Version(string operation) =>
            Checksum("create-only-conflict-v1", operation, SourceRevision, DestinationRevision);
    }

    internal static Guid ReserveShared(string profile, string source, string destination, SkipChoice? skip = null) =>
        Reserve(profile, source, destination, shared: true, skip);

    internal static Guid ReserveMove(string profile, string source, string destination, string sourceRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRevision);
        return Reserve(profile, source, destination, shared: true, move: new(sourceRevision, ActionKind.Move));
    }

    internal static Guid ReserveKeepBoth(string profile, string source, string destination,
        string sourceRevision, string existingRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(existingRevision);
        return Reserve(profile, source, destination, shared: true, reviewed: new(sourceRevision, existingRevision, Replace: false));
    }

    internal static Guid ReserveReplace(string profile, string source, string destination,
        string sourceRevision, string existingRevision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceRevision);
        ArgumentException.ThrowIfNullOrWhiteSpace(existingRevision);
        return Reserve(profile, source, destination, shared: true, reviewed: new(sourceRevision, existingRevision, Replace: true));
    }

    internal static void CreateSharedProfile(string profile) => CreateInitialProfile(profile, SharedMarker);

    internal static void CreateInitialProfile(string profile, string marker)
    {
        RequireProfile(profile);
        using var owner = CreateOwner(profile, marker);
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
            if (BackgroundTransfers.IsProfile(profile))
            {
                var expected = Encoding.ASCII.GetBytes(BackgroundTransfers.Marker(profile));
                if (owner.Length != expected.Length) throw new InvalidDataException("Wrong background profile.");
                Span<byte> binding = stackalloc byte[expected.Length];
                owner.ReadExactly(binding);
                if (!binding.SequenceEqual(expected)) throw new InvalidDataException("The background profile changed.");
                return owner;
            }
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

    private static Guid Reserve(string profile, string source, string destination, bool shared,
        SkipChoice? skip = null, SelectedAction? move = null, ReviewedCopy? reviewed = null)
    {
        RequireProfile(profile);
        // Pin admission before probing either tree and until the proposal is durable.
        var minimum = (move, reviewed) switch
        {
            ({ Verified: true }, _) => PilotSelection.VerifiedMoves,
            (_, { Replace: true }) => PilotSelection.Replacements,
            (null, null) => 1,
            _ => PilotSelection.ReviewedTransfers,
        };
        using var registration = shared ? PilotInstallation.Enter(profile, minimum: minimum) : null;
        var nested = LocalCopyScope.Nested(profile, source, destination,
            alternate: reviewed is { Replace: false }, replace: reviewed is { Replace: true }, verifiedMove: move is { Verified: true });
        LocalCopyScope.RequireSelectable(source, destination);
        if (nested && !shared) throw new InvalidDataException("Subfolders require shared admission.");
        if (!nested && reviewed is not null) throw new InvalidOperationException("A reviewed copy requires both parents.");
        var bindParents = nested || move is not null;
        using var parents = move is { Verified: true } ? LocalCopyScope.HoldVerifiedMove(profile, source, destination)
            : bindParents ? LocalCopyScope.Hold(profile, Path.GetDirectoryName(source)!, Path.GetDirectoryName(destination)!) : null;
        if (move?.ReviewedParents is { } expected && TransferParents.Read(source, destination) != expected)
            throw new IOException("A verified move folder changed. Review the move again.");
        SyncPaths.RequireDirectory(Path.GetDirectoryName(source)!);
        SyncPaths.RequireDirectory(Path.GetDirectoryName(destination)!);
        using var input = FileRevision.OpenOrdinaryFile(source);
        var occupiedPath = Path.Combine(Path.GetDirectoryName(destination)!, Path.GetFileName(source));
        using var existing = reviewed is null ? null : FileRevision.OpenOrdinaryFile(occupiedPath);
        if (reviewed is not null)
        {
            if (FileRevision.ViewerVersion(input) != reviewed.SourceRevision ||
                FileRevision.ViewerVersion(existing!) != reviewed.ExistingRevision ||
                reviewed.SourceRevision.EndsWith(".0", StringComparison.Ordinal) ||
                reviewed.ExistingRevision.EndsWith(".0", StringComparison.Ordinal) ||
                !FileRevision.IsPlainInventoryFile(input.SafeFileHandle) ||
                !FileRevision.IsPlainInventoryFile(existing!.SafeFileHandle) ||
                !NativePath.VerbatimForm(occupiedPath).Equals(SyncPaths.ResolvedPath(existing.SafeFileHandle),
                    StringComparison.OrdinalIgnoreCase) ||
                FileRevision.ReadIdentity(input) == FileRevision.ReadIdentity(existing) ||
                reviewed.Replace && !LocalCopyScope.ExactPair(input, existing, source))
                throw new IOException("The reviewed files have changed.");
            if (!reviewed.Replace)
            {
                if (!LocalCopyScope.Vacant(destination)) throw new IOException("The reviewed new name is occupied.");
            }
        }
        if (bindParents) RequireSelectedSource(input, source, destination, move?.Revision, move is { Verified: true });
        // Bind a guarded copy to the same handle we just validated. The
        // engine still compares the selected revision when it accepts it.
        var action = move;
        if (nested && action is null && reviewed is null)
            action = new(FileRevision.ViewerVersion(input), ActionKind.Copy);
        return WriteTicket(profile, source, destination, shared, skip, action, reviewed);
    }

    internal static void RequireSelectedSource(FileStream input, string source, string destination,
        string? moveRevision, bool verified)
    {
        if (moveRevision is not null && !verified && source[0] != destination[0])
            throw new IOException("Moving between drives requires a reviewed verified move.");
        if (moveRevision is not null && (moveRevision != FileRevision.ViewerVersion(input) ||
            moveRevision.EndsWith(".0", StringComparison.Ordinal)))
            throw new IOException("The selected move source changed.");
        if (verified) RequireVerifiedPair(input, source, destination);
        if (!NativePath.VerbatimForm(source).Equals(SyncPaths.ResolvedPath(input.SafeFileHandle), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose the original file without an alias.");
    }

    internal static async Task<LocalCopyReceipt> SkipReviewedAsync(NamedPipeJsonClient client, string profile,
        Guid id, string epoch, SkipChoice skip, CancellationToken ct)
    {
        // A resolved skip reopens as v4/v5. Never interpret a reviewed
        // replacement (even an unaccepted one) as a skip command.
        RequireProfile(profile);
        var prefix = new TransferQueueStore(profile).TicketPrefix(id);
        SyncPaths.RequireDirectory(Path.GetDirectoryName(prefix)!);
        using (var db = new LocalDatabase(prefix + ".queue", ct, readOnly: true))
            if (db.Scalar("PRAGMA user_version") is not (4 or 5 or 6))
                throw new InvalidDataException("Expected a reviewed skip ticket.");
        var operation = id.ToString("N");
        var conflict = await client.GetLocalCopyConflictAsync(epoch, operation, ct).ConfigureAwait(false);
        if (conflict.Epoch != epoch || conflict.OperationId != operation ||
            conflict.ConflictId != operation + "-destination" || conflict.Version != skip.Version(operation) ||
            conflict.SourceRevision != skip.SourceRevision || conflict.DestinationRevision != skip.DestinationRevision)
            throw new InvalidDataException("The copy conflict changed. Review both files again.");
        var receipt = await client.ResolveLocalCopyConflictAsync(epoch, operation, skip.CommandId,
            conflict.ConflictId, conflict.Version, "skip", ct).ConfigureAwait(false);
        if (receipt is not { Status: "failed", Reason: "destinationExists", UndoEligible: false, Revision: null }
            || receipt.SourceRevision != skip.SourceRevision)
            throw new InvalidDataException("The engine did not confirm the reviewed skip.");
        return await ProjectAndAcknowledgeAsync(client, profile, id, receipt, ct).ConfigureAwait(false);
    }

    internal static async Task<LocalCopyReceipt> SubmitAsync(NamedPipeJsonClient client, string profile, Guid id,
        CancellationToken ct = default, Action<Intent>? validate = null)
    {
        var proposal = ReadIntent(profile, id, ct);
        validate?.Invoke(proposal);
        if (proposal.Move || proposal.Folder || proposal.ReplacementRevision is not null)
            throw new InvalidDataException("Expected a create-only copy ticket.");
        var receipt = await client.SubmitLocalCopyAsync(id.ToString("N"), proposal.Source, proposal.Destination, ct)
            .ConfigureAwait(false);
        return await ProjectAndAcknowledgeAsync(client, profile, id, receipt, ct).ConfigureAwait(false);
    }

    internal static async Task<LocalCopyReceipt> SubmitReplaceAsync(NamedPipeJsonClient client, string profile,
        Guid id, string epoch, CancellationToken ct = default)
    {
        var proposal = ReadIntent(profile, id, ct);
        if (proposal.ReplacementRevision is null || proposal.Revision is null)
            throw new InvalidDataException("Expected a replacement with both reviewed revisions.");
        if (!PilotInstallation.SupportsReplacement(profile))
            throw new InvalidDataException("This installation cannot read replacement tickets.");
        using var owner = OpenSharedProfile(profile);
        var receipt = await client.SubmitLocalReplaceAsync(epoch, id.ToString("N"), proposal.Source, proposal.Destination,
            proposal.Revision, proposal.ReplacementRevision, ct).ConfigureAwait(false);
        return await ProjectAndAcknowledgeAsync(client, profile, id, receipt, ct).ConfigureAwait(false);
    }

    internal static async Task<LocalCopyReceipt> SubmitMoveAsync(NamedPipeJsonClient client, string profile,
        Guid id, string epoch, CancellationToken ct, Action<Intent>? validate = null)
    {
        var proposal = ReadIntent(profile, id, ct);
        validate?.Invoke(proposal);
        if (!proposal.Move || proposal.Revision is null)
            throw new InvalidDataException("Expected a move with a verified source revision.");
        if (proposal.VerifiedMove)
        {
            if (!PilotInstallation.SupportsVerifiedMove(profile))
                throw new InvalidDataException("This installation cannot read verified move tickets.");
            RequireVerifiedMoveScope(profile, proposal.Source, proposal.Destination);
        }
        var receipt = await client.SubmitLocalMoveAsync(epoch, id.ToString("N"), proposal.Source, proposal.Destination,
            proposal.Revision, ct).ConfigureAwait(false);
        return await ProjectAndAcknowledgeAsync(client, profile, id, receipt, ct).ConfigureAwait(false);
    }

    internal static async Task<LocalCopyReceipt> GetReceiptAsync(NamedPipeJsonClient client, string profile, Guid id,
        CancellationToken ct = default)
    {
        // Projection below validates the receipt against the current ticket.
        var snapshot = await FetchSnapshotAsync(client, id, null, ct).ConfigureAwait(false);
        // A read-only snapshot never attempts recovery. Only an explicit request
        // for a receipt may settle an abandoned acceptance under the ticket lease.
        var receipt = snapshot.Receipt ??
            await client.GetLocalCopyReceiptAsync(id.ToString("N"), ct).ConfigureAwait(false);
        if (snapshot.Acknowledged)
        {
            Project(profile, id, receipt, ct, requireAcknowledged: true);
            return receipt;
        }
        return await ProjectAndAcknowledgeAsync(client, profile, id, receipt, ct).ConfigureAwait(false);
    }

    internal static async Task<LocalCopySnapshot> ReadSnapshotAsync(NamedPipeJsonClient client, string profile,
        Guid id, CancellationToken ct, LocalCopySnapshot? previous = null) =>
        (await ReadSnapshotWithIntentAsync(client, profile, id, previous, ct).ConfigureAwait(false)).Snapshot;

    internal static async Task<(LocalCopySnapshot Snapshot, Intent? Transfer)> ReadSnapshotWithIntentAsync(
        NamedPipeJsonClient client, string profile, Guid id, LocalCopySnapshot? previous, CancellationToken ct)
    {
        var snapshot = await FetchSnapshotAsync(client, id, previous, ct).ConfigureAwait(false);
        var transfer = snapshot.Receipt is { } receipt
            ? ValidateReceipt(profile, id, receipt, ct, snapshot.Acknowledged) : null;
        return (snapshot, transfer);
    }

    private static async Task<LocalCopySnapshot> FetchSnapshotAsync(NamedPipeJsonClient client, Guid id,
        LocalCopySnapshot? previous, CancellationToken ct)
    {
        var snapshot = await client.GetLocalCopySnapshotAsync(id.ToString("N"), ct).ConfigureAwait(false);
        ValidateSnapshot(id, snapshot, previous);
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

    internal static Task AcknowledgeAsync(NamedPipeJsonClient client, LocalCopyReceipt receipt, CancellationToken ct) =>
        new ReceiptAck(receipt).SendAsync(client, ct);

    internal readonly record struct ReceiptAck
    {
        private readonly string _operationId, _receiptId, _digest;
        private readonly long _sequence;

        internal ReceiptAck(LocalCopyReceipt receipt) =>
            (_operationId, _receiptId, _digest, _sequence) =
            (receipt.OperationId, receipt.ReceiptId, receipt.IntentDigest, receipt.Sequence);

        internal async Task SendAsync(NamedPipeJsonClient client, CancellationToken ct)
        {
            if (!await client.AcknowledgeLocalCopyAsync(_operationId, _receiptId, _digest, _sequence, ct)
                    .ConfigureAwait(false))
                throw new InvalidDataException("The service did not acknowledge the local copy receipt.");
        }
    }

    internal static string Checksum(params string[] fields) =>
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

    internal static (string Source, string Destination, bool Accepted) ReadProposal(string profile, Guid id, CancellationToken ct)
    {
        var p = ReadIntent(profile, id, ct);
        return (p.Source, p.Destination, p.Accepted);
    }

    internal static bool IsMove(string profile, Guid id, CancellationToken ct) => ReadIntent(profile, id, ct).Move;

    internal static bool IsReplacement(string profile, Guid id, CancellationToken ct) =>
        ReadIntent(profile, id, ct).ReplacementRevision is not null;

    internal static Intent ReadTransfer(string profile, Guid id, CancellationToken ct) => ReadIntent(profile, id, ct);

    // Use the confirmed pair for this exact history version to enable controls.
    // The service independently validates the full journal before any rename.
    internal static string? PublishedOriginal(string profile, Guid id, LocalCopyHistory history, CancellationToken ct)
    {
        var intent = ReadIntent(profile, id, ct);
        var selected = intent.VerifiedMove ? intent.Revision : intent.ReplacementRevision;
        if (!intent.Accepted || selected is null || history.Revision is null) return null;
        if (intent.VerifiedMove ? !PilotInstallation.SupportsVerifiedMove(profile)
            : !PilotInstallation.SupportsReplacement(profile)) return null;
        var path = new TransferQueueStore(profile).TicketPrefix(id) + ".queue";
        using var db = new LocalDatabase(path, ct, readOnly: true);
        using var query = db.Prepare("""
            SELECT original,replacement,checksum FROM replacement_steps
            WHERE version=? AND phase='published' AND version=(SELECT MAX(version) FROM replacement_steps)
            """);
        if (!query.Bind(1, history.Version).Read()) return null;
        var original = query.Text(0);
        var stamp = Checksum("replace-step-v1", intent.Digest,
            history.Version.ToString(System.Globalization.CultureInfo.InvariantCulture), "published", original, history.Revision);
        return query.Text(1) == history.Revision && query.Text(2) == stamp &&
            SameMovedFile(selected, original) && !query.Read() ? original : null;
    }

    internal static void CheckHistoryParents(string profile, Guid id, CancellationToken ct, bool snapshot = false)
    {
        var intent = ReadIntent(profile, id, ct);
        if (intent.VerifiedMove)
        {
            if (snapshot) RequireVerifiedMoveSnapshotScope(profile, intent.Source, intent.Destination);
            else RequireVerifiedMoveScope(profile, intent.Source, intent.Destination);
        }
        if (intent.SourceParent is not null && (intent.SourceParent != LocalCopyScope.Identity(intent.Source)
            || intent.DestinationParent != LocalCopyScope.Identity(intent.Destination)))
            throw new IOException("A copy folder has changed.");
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
            ("completed", "moved", true) => SameMovedFile(receipt.SourceRevision, receipt.Revision),
            ("completed", "verifiedMove", true) => VerifiedPublication(receipt.SourceRevision, receipt.Revision),
            ("completed", "folderCreated", false) => FolderPublication(receipt.SourceRevision, receipt.Revision)
                || CrossFolderPublication(receipt.SourceRevision, receipt.Revision),
            ("failed", "destinationExists" or "cancelledBeforeStart", false) => receipt.Revision is null,
            ("needsReview", "interrupted" or "inspectionFailed" or "ownershipUncertain", false) => receipt.Revision is null,
            _ => false,
        };
        if (!valid)
            throw new InvalidDataException("Invalid local copy outcome or Undo revision.");
    }

    // A handle rename can change the NTFS change time, never the volume,
    // file ID, length, creation time or last write time.
    internal static bool SameMovedFile(string source, string? destination)
    {
        if (destination is null) return false;
        var fields = source.Split('.');
        var moved = destination.Split('.');
        return fields.Length == 6 && moved.Length == 6 &&
            fields.Take(5).SequenceEqual(moved.Take(5)) &&
            fields.Concat(moved).All(value => value.Length is > 0 and <= 32 && value.All(char.IsAsciiHexDigitLower)) &&
            fields[1] != "0" && fields[5] != "0" && moved[5] != "0";
    }

    // Group a page by operation to open each ticket only once. A lone
    // acknowledgement must match the terminal result from an earlier page.
    internal static IReadOnlyList<LocalCopyReceipt> ValidateTickets(string profile, LocalCopyChange[] entries,
        Func<string, LocalCopyReceipt?> earlier, CancellationToken ct)
    {
        List<LocalCopyReceipt>? previous = null;
        foreach (var changes in entries.GroupBy(change => change.OperationId, StringComparer.Ordinal))
        {
            var id = Guid.ParseExact(changes.Key, "N");
            var acknowledged = changes.Last().State == "acknowledged";
            var receipt = changes.SingleOrDefault(change => change.Receipt is not null)?.Receipt;
            if (acknowledged && receipt is null)
            {
                receipt = earlier(changes.Key) ?? throw new InvalidDataException("Missing acknowledged receipt.");
                (previous ??= []).Add(receipt);
            }
            if (receipt is not null)
                ValidateReceipt(profile, id, receipt, ct, acknowledged);
            else if (!ReadIntent(profile, id, ct).Accepted)
                throw new InvalidDataException("A profile change refers to an unaccepted local copy.");
        }
        return previous is null ? [] : previous;
    }

    internal const string CopyIntentTag = "local-copy-v1:create-only:staged:flush";

    internal static Intent ValidateReceipt(string profile, Guid id, LocalCopyReceipt receipt, CancellationToken ct,
        bool requireAcknowledged = false)
    {
        ValidateReceiptShape(id, receipt);
        var proposal = ReadIntent(profile, id, ct, receipt, requireAcknowledged);
        ValidateOutcome(profile, proposal, receipt);
        return proposal;
    }

    private static (string Tag, string Success) Contract(long layout) => layout switch
    {
        7 => ("local-move-v1:create-only:rename", "moved"),
        9 => ("local-replace-v1:retain:staged:flush", "published"),
        10 => ("local-move-v2:create-only:staged:retain", "verifiedMove"),
        11 => ("local-folder-v1:create-only", "folderCreated"),
        12 => ("cross-folder-v1:create-only", "folderCreated"),
        _ => (CopyIntentTag, "published"),
    };

    internal static void ValidateOutcome(string profile, Intent proposal, LocalCopyReceipt receipt)
    {
        var (tag, success) = Contract(proposal.Layout);
        var digest = Checksum(tag, profile, proposal.Digest, receipt.SourceRevision);
        if (!proposal.Accepted || receipt.Source != proposal.Source || receipt.Destination != proposal.Destination
            || receipt.Status == "completed" && (receipt.Reason != success ||
                proposal.Folder && !MatchesFolderReceipt(proposal, receipt.Revision))
            || proposal.Revision is not null && proposal.Revision != receipt.SourceRevision
            || receipt.IntentDigest != digest)
            throw new InvalidDataException("The receipt does not match the accepted local copy.");
    }

    internal static void Project(string profile, Guid id, LocalCopyReceipt receipt, CancellationToken ct,
        bool requireAcknowledged = false)
    {
        ValidateReceipt(profile, id, receipt, ct, requireAcknowledged);
        // Apply the receipt key and the original Undo revision in one transaction.
        // Replaying an old receipt must never adopt a replacement at the same path.
        using var db = new LocalDatabase(Path.Combine(profile, "copy-history.db"), ct);
        db.Execute("PRAGMA synchronous=FULL;");
        using var transaction = db.Begin();
        EnsureHistory(db);
        using var projection = new LocalCopyProjection(db);
        projection.RequireCompatibleSchema();
        projection.Write(receipt);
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

    // Rehydrate only a projected, still-owned destination. The returned result
    // carries the original revision so UndoStack also rechecks it at use time.
    internal static TransferResult? UndoCandidate(string profile, Guid id, LocalCopyReceipt receipt, CancellationToken ct)
    {
        // A legacy copy Undo would remove the only remaining file after a move.
        // Only a flat v4 copy is safe here. Replacements must restore the retained original.
        if (ReadProjectedCopy(profile, id, receipt, ct) is not { SourceParent: null }
            || receipt.Reason != "published"
            || FileRevision.Read(receipt.Destination) != receipt.Revision)
            return null;
        return new TransferResult
        {
            Source = receipt.Source,
            Destination = receipt.Destination,
            Revision = receipt.Revision,
        };
    }

    internal static bool HasProjectedCopy(string profile, Guid id, LocalCopyReceipt receipt, CancellationToken ct) =>
        ReadProjectedCopy(profile, id, receipt, ct) is not null;

    private static Intent? ReadProjectedCopy(string profile, Guid id, LocalCopyReceipt receipt, CancellationToken ct)
    {
        // The monitor can reuse a terminal snapshot. Check the current ticket
        // and projection again before offering or dispatching Undo or Redo.
        var transfer = ValidateReceipt(profile, id, receipt, ct, requireAcknowledged: true);
        if (!receipt.UndoEligible) return null;
        using var db = new LocalDatabase(Path.Combine(profile, "copy-history.db"), ct, readOnly: true);
        using var snapshot = db.BeginRead();
        using var projection = new LocalCopyProjection(db);
        projection.RequireCompatibleSchema();
        var found = projection.Contains(receipt);
        snapshot.Commit();
        return found ? transfer : null;
    }
}
