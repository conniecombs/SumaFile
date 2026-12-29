using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// A drive letter or path may identify a different volume after review.
internal sealed record TransferParents(string Source, string Destination)
{
    internal static TransferParents Read(string source, string destination) =>
        new(LocalCopyScope.Identity(source), LocalCopyScope.Identity(destination));

    internal bool CrossVolume => Source.Split('.')[0] != Destination.Split('.')[0];

    // Drive letters can change or have identical volume serials. A missing
    // destination parent is only a tree preview. Recheck after its creation.
    internal bool RequiresVerifiedMove(string sourcePath, string destinationPath) =>
        sourcePath[0] != destinationPath[0] || Destination.Length != 0 && CrossVolume;

    // Unlike a file move, folder creation has no verified-copy fallback.
    // Refuse ambiguous serials and recheck when creating the ticket.
    internal void RequireFolderDrives(string source, string destination)
    {
        if (Source.Length == 0 || Destination.Length == 0 || source.Length == 0 || destination.Length == 0 ||
            (source[0] != destination[0]) != CrossVolume)
            throw new IOException("Cannot confirm the folder volumes. Check both drives before creating folders.");
    }
}

// The compatibility boundary with store/proposal.rs. Decoding an existing
// ticket is lexical and must work with disconnected data volumes.
internal static partial class LocalCopyPilot
{
    private sealed record ReviewedCopy(string SourceRevision, string ExistingRevision, bool Replace);
    private enum ActionKind { Copy = 5, Move = 7, VerifiedMove = 10, CreateFolder = 11, CrossFolder = 12 }
    private sealed record SelectedAction(string Revision, ActionKind Kind, TransferParents? ReviewedParents = null)
    {
        internal bool Verified => Kind == ActionKind.VerifiedMove;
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
            12 => Checksum("cross-folder-proposal-v1", operation, source, destination, from, to, revision),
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

    private static ActionKind HandoffKind(bool move, string source, string destination, TransferParents parents) =>
        !move ? ActionKind.Copy : parents.RequiresVerifiedMove(source, destination) ? ActionKind.VerifiedMove : ActionKind.Move;

    internal static void CreateBackgroundProposal(string path, Guid id, string source, string destination,
        string revision, TransferParents parents, bool move) =>
        CreateProposal(path, id.ToString("N"), source, destination, true, null,
            new(revision, HandoffKind(move, source, destination, parents), parents), null);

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

    internal sealed record Intent(string Source, string Destination, bool Accepted, string Digest,
        string? SourceParent, string? DestinationParent, string? Revision, long Layout, string? ReplacementRevision)
    {
        internal bool Move => Layout is 7 or 10;
        internal bool Replace => Layout == 9;
        internal bool VerifiedMove => Layout == 10;
        internal bool Folder => Layout is 11 or 12;

        // Returning a job must work with either drive offline. Only the
        // original operation kind is eligible, never a replace or a skip.
        internal bool IsUnacceptedHandoff(string source, string destination, bool move) =>
            !Accepted && Source == source && Destination == destination &&
            SourceParent is not null && DestinationParent is not null &&
            Layout == (long)HandoffKind(move, source, destination, new(SourceParent, DestinationParent));
    }

    internal static Intent ReadIntent(string profile, Guid id, CancellationToken ct) =>
        ReadIntent(profile, id, ct, null, false);

    private static Intent ReadIntent(string profile, Guid id, CancellationToken ct,
        LocalCopyReceipt? receipt, bool requireAcknowledged)
    {
        RequireProfile(profile);
        var prefix = new TransferQueueStore(profile).TicketPrefix(id);
        SyncPaths.RequireDirectory(Path.GetDirectoryName(prefix)!);
        using var db = new LocalDatabase(prefix + ".queue", ct, readOnly: true);
        using var snapshot = db.BeginRead();
        var intent = ReadStoredIntent(db, profile, id);
        if (receipt is not null) RequireTerminal(db, receipt, requireAcknowledged ? true : null);
        snapshot.Commit();
        return intent;
    }

    internal static Intent ReadStoredIntent(LocalDatabase db, string profile, Guid id)
    {
        var version = db.Scalar("PRAGMA user_version");
        if (!TransferStorage.Proposal.Supports(version) && !TransferStorage.Reviewed.Supports(version))
            throw new InvalidDataException("This queue record is not a local copy proposal.");
        using var query = db.Prepare("""
            SELECT id,source,destination,checksum,accepted,
                typeof(id)='text' AND typeof(source)='text' AND typeof(destination)='text'
                AND typeof(checksum)='text' AND typeof(accepted)='integer' AND accepted IN (0,1)
            FROM proposal
            """);
        var operation = id.ToString("N");
        if (!query.Read() || query.Int(5) != 1 || query.Text(0) != operation)
            throw new InvalidDataException("Missing or mismatched local copy proposal.");
        var source = query.Text(1);
        var destination = query.Text(2);
        var accepted = query.Int(4);
        string? from = null, to = null, revision = null;
        var folder = version is 11 or 12;
        if (folder) RequireFolderPair(profile, source, destination);
        var nested = folder || LocalCopyScope.Nested(profile, source, destination,
            alternate: version == 8, replace: version == 9, verifiedMove: version == 10);
        var move = version is 7 or 10;
        if (!move && nested != (folder || version is 5 or 8 or 9)) throw new InvalidDataException("Copy ticket has the wrong scope.");
        if (nested || move)
        {
            using var parents = db.Prepare("SELECT source_parent,destination_parent,selected_revision FROM proposal");
            if (!parents.Read()) throw new InvalidDataException("Missing copy folder identities.");
            from = parents.Text(0);
            to = parents.Text(1);
            revision = parents.Text(2);
            if (from.Length == 0 || to.Length == 0 || revision.Length == 0 || version == 10 && !BoundRevision(revision)
                || folder && !FolderRevision(revision)
                || version == 12 && (!BackgroundTransfers.IsProfile(profile) || !CrossFolderParents(from, to, revision)))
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

    internal static void RequirePendingAttempt(LocalDatabase db, string profile, Intent proposal, string digest)
    {
        using var row = db.Prepare("""
            SELECT source_revision, intent_digest=?1 COLLATE BINARY AND status='accepted' COLLATE BINARY
                AND reason='' AND revision IS NULL AND checksum=?2 COLLATE BINARY AND sequence=1 AND acknowledged=0
                AND typeof(source_revision)='text' AND instr(source_revision,char(0))=0
            FROM copy_attempt
            """);
        row.Bind(1, digest).Bind(2, Checksum(digest, "accepted", "", ""));
        if (!row.Read() || row.Int(1) != 1 || row.Text(0) is not { Length: > 0 } revision
            || proposal.Revision is not null && revision != proposal.Revision
            || Checksum(Contract(proposal.Layout).Tag, profile, proposal.Digest, revision) != digest || row.Read())
            throw new InvalidDataException("Transfer ticket and pending attempt disagree.");
    }

    // The intent digest alone cannot establish the outcome. Bind the
    // projection to the terminal row in the same snapshot as the proposal.
    // An ACK may arrive after the page was frozen. It cannot disappear.
    internal static void RequireTerminal(LocalDatabase db, LocalCopyReceipt receipt, bool? acknowledged)
    {
        using var row = db.Prepare("""
            SELECT source_revision=?1 COLLATE BINARY AND intent_digest=?2 COLLATE BINARY
                AND status=?3 COLLATE BINARY AND reason=?4 COLLATE BINARY
                AND revision IS ?5 COLLATE BINARY AND checksum=?6 COLLATE BINARY
                AND sequence=2 AND acknowledged IN (0,1) AND (?7=-1 OR acknowledged=?7)
            FROM copy_attempt
            """);
        var checksum = Checksum(receipt.IntentDigest, receipt.Status, receipt.Reason, receipt.Revision ?? "");
        row.Bind(1, receipt.SourceRevision).Bind(2, receipt.IntentDigest).Bind(3, receipt.Status)
            .Bind(4, receipt.Reason).Bind(5, receipt.Revision).Bind(6, checksum)
            .Bind(7, acknowledged is null ? -1 : acknowledged.Value ? 1 : 0);
        if (!row.Read() || row.Int(0) != 1 || row.Read())
            throw new InvalidDataException("Transfer ticket and terminal receipt disagree.");
    }

    private static bool BoundRevision(string revision) => revision.Split('.') is { Length: 6 } fields &&
        fields[1] != "0" && fields[5] != "0" &&
        fields.All(part => part.Length is > 0 and <= 32 && part.All(char.IsAsciiHexDigitLower));
}
