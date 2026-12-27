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

    private sealed record ReviewedCopy(string SourceRevision, string ExistingRevision, bool Replace);
    private enum ActionKind { Move = 7, VerifiedMove = 10, CreateFolder = 11 }
    private sealed record SelectedAction(string Revision, ActionKind Kind, VerifiedMoveParents? ReviewedParents = null)
    {
        internal bool Verified => Kind == ActionKind.VerifiedMove;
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
        var bindParents = nested || move is not null;
        using var parents = move is { Verified: true } ? LocalCopyScope.HoldVerifiedMove(profile, source, destination)
            : bindParents ? LocalCopyScope.Hold(profile, Path.GetDirectoryName(source)!, Path.GetDirectoryName(destination)!) : null;
        if (move?.ReviewedParents is { } expected && VerifiedMoveParents.Read(source, destination) != expected)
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
        if (move is not null && (move.Revision != FileRevision.ViewerVersion(input) ||
            move.Revision.EndsWith(".0", StringComparison.Ordinal)))
            throw new IOException("The selected move source changed.");
        if (move is { Verified: true }) RequireVerifiedPair(input, source, destination);
        if (bindParents && !NativePath.VerbatimForm(source).Equals(SyncPaths.ResolvedPath(input.SafeFileHandle), StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose the original file without an alias.");
        return WriteTicket(profile, source, destination, shared, nested, skip, move, reviewed);
    }

    private static Guid WriteTicket(string profile, string source, string destination, bool shared,
        bool nested, SkipChoice? skip, SelectedAction? action, ReviewedCopy? reviewed)
    {
        var id = Guid.NewGuid();
        var operation = id.ToString("N");
        var prefix = new TransferQueueStore(profile).TicketPrefix(id);
        // A single-ticket profile remains bound to its original GUID, even after a crash.
        using var owner = shared ? OpenSharedProfile(profile) : CreateOwner(profile, operation);
        using var lease = TransferTicket.AcquireLease(prefix);
        var path = prefix + ".queue";
        CreateProposal(path, operation, source, destination, nested, skip, action, reviewed);
        return id;
    }

    private static string SelectedDigest(long layout, string operation, string source, string destination,
        string from, string to, string revision, string? existing) => layout switch
        {
            5 => Checksum(operation, source, destination, from, to, revision),
            11 => Checksum("folder-proposal-v1", operation, source, destination, from, to, revision),
            7 or 10 => Checksum(layout == 10 ? "verified-move-proposal-v1" : "move-proposal-v1",
                operation, source, destination, from, to, revision),
            8 or 9 when existing is not null => Checksum(layout == 9 ? "replace-proposal-v1" : "keep-both-v1",
                operation, source, destination, from, to, revision, existing),
            _ => throw new InvalidDataException("Unknown transfer selection."),
        };

    // Migration may create a flat v4 copy. Every guarded layout must go
    // through reservation before reading a selected parent or writing a ticket.
    internal static void CreateProposal(string path, string operation, string source, string destination) =>
        CreateProposal(path, operation, source, destination, false, null, null, null);

    private static void CreateProposal(string path, string operation, string source, string destination,
        bool nested, SkipChoice? skip, SelectedAction? action, ReviewedCopy? reviewed)
    {
        if (reviewed is not null && (!nested || skip is not null || action is not null))
            throw new InvalidOperationException("A reviewed copy requires its own proposal and both parents.");
        if (skip is not null && action is not null)
            throw new InvalidOperationException("This action cannot use a copy conflict choice.");
        var version = skip?.Version(operation);
        string Seal(string digest) => skip is null ? digest :
            Checksum("skip-only-v1", digest, skip.CommandId, version!, nested ? "5" : "4");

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
        if (nested || action is not null)
        {
            // Persist the verified review even if a drive disappears after
            // preflight. The service must see the exact folders confirmed.
            var from = action?.ReviewedParents?.Source ?? LocalCopyScope.Identity(source);
            var to = action?.ReviewedParents?.Destination ?? LocalCopyScope.Identity(destination);
            var revision = action?.Revision ?? reviewed?.SourceRevision ?? FileRevision.Read(source);
            if (revision.Length == 0) throw new IOException("Cannot identify the selected source.");
            db.Execute("""
                ALTER TABLE proposal ADD COLUMN source_parent TEXT;
                ALTER TABLE proposal ADD COLUMN destination_parent TEXT;
                ALTER TABLE proposal ADD COLUMN selected_revision TEXT;
                PRAGMA user_version=5;
                """);
            if (action is not null) db.Execute($"PRAGMA user_version={(int)action.Kind};");
            if (reviewed is not null) db.Execute("""
                ALTER TABLE proposal ADD COLUMN existing_revision TEXT NOT NULL DEFAULT '';
                PRAGMA user_version=8;
                """);
            if (reviewed is { Replace: true }) db.Execute("PRAGMA user_version=9;");
            using var insert = db.Prepare(reviewed is null ? """
                INSERT INTO proposal(id,source,destination,checksum,source_parent,destination_parent,selected_revision)
                VALUES(?,?,?,?,?,?,?)
                """ : """
                INSERT INTO proposal(id,source,destination,checksum,source_parent,destination_parent,selected_revision,existing_revision)
                VALUES(?,?,?,?,?,?,?,?)
                """);
            insert.Bind(1, operation).Bind(2, source).Bind(3, destination)
                .Bind(4, Seal(SelectedDigest(db.Scalar("PRAGMA user_version"), operation, source, destination, from, to,
                    revision, reviewed?.ExistingRevision)))
                .Bind(5, from).Bind(6, to).Bind(7, revision);
            if (reviewed is not null) insert.Bind(8, reviewed.ExistingRevision);
            insert.Run();
        }
        else
        {
            using var insert = db.Prepare("INSERT INTO proposal(id,source,destination,checksum) VALUES(?,?,?,?)");
            insert.Bind(1, operation).Bind(2, source).Bind(3, destination)
                .Bind(4, Seal(Checksum(operation, source, destination))).Run();
        }
        if (skip is not null)
        {
            // A crash before resolution must never leave an ordinary copy proposal.
            // Only the engine can consume this choice, atomically with its receipt.
            db.Execute("""
                PRAGMA user_version=6;
                CREATE TABLE skip_choice(command TEXT PRIMARY KEY, version TEXT NOT NULL, layout INTEGER NOT NULL);
                """);
            using var choice = db.Prepare("INSERT INTO skip_choice(command,version,layout) VALUES(?,?,?)");
            choice.Bind(1, skip.CommandId).Bind(2, version!).Bind(3, nested ? 5 : 4).Run();
        }
        transaction.Commit();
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
        CancellationToken ct = default)
    {
        var proposal = ReadIntent(profile, id, ct);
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
        Guid id, string epoch, CancellationToken ct)
    {
        var proposal = ReadIntent(profile, id, ct);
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

    internal sealed record Intent(string Source, string Destination, bool Accepted, string Digest,
        string? SourceParent, string? DestinationParent, string? Revision, long Layout, string? ReplacementRevision)
    {
        internal bool Move => Layout is 7 or 10;
        internal bool Replace => Layout == 9;
        internal bool VerifiedMove => Layout == 10;
        internal bool Folder => Layout == 11;
    }

    private static Intent ReadIntent(string profile, Guid id, CancellationToken ct)
    {
        RequireProfile(profile);
        var prefix = new TransferQueueStore(profile).TicketPrefix(id);
        SyncPaths.RequireDirectory(Path.GetDirectoryName(prefix)!);
        using var db = new LocalDatabase(prefix + ".queue", ct, readOnly: true);
        var version = db.Scalar("PRAGMA user_version");
        if (version is not (4 or 5 or 7 or 8 or 9 or 10 or 11))
            throw new InvalidDataException("This queue record is not a local copy proposal.");
        using var query = db.Prepare("SELECT id,source,destination,checksum,accepted FROM proposal");
        var operation = id.ToString("N");
        if (!query.Read() || query.Text(0) != operation)
            throw new InvalidDataException("Missing or mismatched local copy proposal.");
        var source = query.Text(1);
        var destination = query.Text(2);
        var accepted = query.Int(4);
        string? from = null, to = null, revision = null;
        if (version == 11) RequireFolderPair(profile, source, destination);
        var nested = version == 11 || LocalCopyScope.Nested(profile, source, destination,
            alternate: version == 8, replace: version == 9, verifiedMove: version == 10);
        var move = version is 7 or 10;
        if (!move && nested != (version is 5 or 8 or 9 or 11)) throw new InvalidDataException("Copy ticket has the wrong scope.");
        if (nested || move)
        {
            using var parents = db.Prepare("SELECT source_parent,destination_parent,selected_revision FROM proposal");
            if (!parents.Read()) throw new InvalidDataException("Missing copy folder identities.");
            from = parents.Text(0);
            to = parents.Text(1);
            revision = parents.Text(2);
            if (from.Length == 0 || to.Length == 0 || revision.Length == 0 || version == 10 && !BoundRevision(revision)
                || version == 11 && !FolderRevision(revision))
                throw new InvalidDataException("Missing copy identity.");
        }
        string? existing = null;
        if (version is 8 or 9)
        {
            using var conflict = db.Prepare("SELECT existing_revision FROM proposal");
            if (!conflict.Read() || (existing = conflict.Text(0)).Length == 0 || existing.Contains('\0') ||
                version == 9 && (!BoundRevision(existing) || !BoundRevision(revision!)))
                throw new InvalidDataException("Missing existing file revision.");
        }
        var digest = nested || move ? SelectedDigest(version, operation, source, destination, from!, to!, revision!, existing)
            : Checksum(operation, source, destination);
        if (accepted is not (0 or 1) || query.Text(3) != digest || query.Read())
            throw new InvalidDataException("The local copy proposal is inconsistent.");
        return new(source, destination, accepted == 1, digest, from, to, revision, version, version == 9 ? existing : null);
    }

    private static bool BoundRevision(string revision) => revision.Split('.') is { Length: 6 } fields &&
        fields[1] != "0" && fields[5] != "0" &&
        fields.All(part => part.Length is > 0 and <= 32 && part.All(char.IsAsciiHexDigitLower));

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
            ("completed", "folderCreated", false) => FolderPublication(receipt.SourceRevision, receipt.Revision),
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

    internal static void ValidateChange(string profile, LocalCopyChange change, CancellationToken ct)
    {
        var id = Guid.ParseExact(change.OperationId, "N");
        if (change.Receipt is { } receipt)
            ValidateReceipt(profile, id, receipt, ct);
        else if (!ReadProposal(profile, id, ct).Accepted)
            throw new InvalidDataException("A profile change refers to an unaccepted local copy.");
    }

    internal static void ValidateReceipt(string profile, Guid id, LocalCopyReceipt receipt, CancellationToken ct)
    {
        ValidateReceiptShape(id, receipt);
        var proposal = ReadIntent(profile, id, ct);
        var (tag, success) = proposal.Layout switch
        {
            7 => ("local-move-v1:create-only:rename", "moved"),
            9 => ("local-replace-v1:retain:staged:flush", "published"),
            10 => ("local-move-v2:create-only:staged:retain", "verifiedMove"),
            11 => ("local-folder-v1:create-only", "folderCreated"),
            _ => ("local-copy-v1:create-only:staged:flush", "published"),
        };
        var digest = Checksum(tag, profile, proposal.Digest, receipt.SourceRevision);
        if (!proposal.Accepted || receipt.Source != proposal.Source || receipt.Destination != proposal.Destination
            || receipt.Status == "completed" && receipt.Reason != success
            || proposal.Revision is not null && proposal.Revision != receipt.SourceRevision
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
        // A legacy copy Undo would remove the only remaining file after a move.
        // Only a flat v4 copy is safe here. Replacements must restore the retained original.
        if (!HasProjectedCopy(profile, id, receipt, ct)
            || receipt.Reason != "published"
            || ReadIntent(profile, id, ct).SourceParent is not null
            || FileRevision.Read(receipt.Destination) != receipt.Revision)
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
                AND status='completed' AND reason=? AND undo_eligible=1
            """);
        return query.Bind(1, receipt.ReceiptId).Bind(2, receipt.OperationId).Bind(3, receipt.AttemptId)
                .Bind(4, receipt.IntentDigest).Bind(5, receipt.Source).Bind(6, receipt.Destination)
                .Bind(7, receipt.Revision).Bind(8, receipt.SourceRevision).Bind(9, receipt.Reason).Read();
    }
}
