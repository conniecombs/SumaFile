using SimpleFile.Core.Storage;
using System.Security.Cryptography;

namespace SimpleFile.Core;

// Only user-selected, never-started single files can change owners. An
// original and a published engine proposal may never both be runnable.
// An interruption between the two renames leaves the original intact in
// the background profile and requires another explicit user review.
internal static class BackgroundQueue
{
    internal sealed record Candidate(SavedTransfer Job, string Hash, string TicketRevision, bool Archived)
    {
        internal string Verb => Job.Move ? "Move" : "Copy";
        public override string ToString() => (Archived ? "Continue handoff · " : "") + Verb + " · " + Job.Route;
        internal string Target => Path.Combine(Job.Destination, Path.GetFileName(Job.FirstSource));
    }

    internal sealed record Review(Candidate Selection, string Revision, TransferParents Parents)
    {
        internal bool VerifiedMove => Selection.Job.Move && Parents.RequiresVerifiedMove(Selection.Job.FirstSource, Selection.Target);

        internal void RequireProposal(LocalCopyPilot.Intent intent)
        {
            var job = Selection.Job;
            if (!intent.IsUnacceptedHandoff(job.FirstSource, Selection.Target, job.Move) ||
                intent.Revision != Revision || intent.SourceParent != Parents.Source ||
                intent.DestinationParent != Parents.Destination)
                throw new IOException("The saved proposal changed or was already accepted. Check the transfer status.");
        }
    }

    private static string Profile => BackgroundTransfers.Profile;
    private static string Ordinary => SumaFilePaths.DataDirectory;
    private static string Archive(Guid id) => Path.Combine(Profile, $"legacy-{id:N}.saved");
    private static string Prefix(Guid id, bool background) =>
        new TransferQueueStore(background ? Profile : Ordinary).TicketPrefix(id);

    internal static Candidate[] Available(CancellationToken ct)
    {
        using var mode = WriterModeGate.EnterBackground();
        BackgroundTransfers.RequireProfile(Profile);
        var queue = Path.Combine(Ordinary, "transfer-queue");
        if (!Directory.Exists(queue)) return [];
        using var held = HoldQueue(queue);
        var result = new List<Candidate>();
        // Listing a queue never opens a source, contacts a saved drive or
        // creates a missing ticket. Invalid or busy records stay untouched.
        foreach (var path in Directory.EnumerateFiles(Profile, "legacy-*.saved")
                     .Concat(Directory.EnumerateFiles(queue, "*.queue")))
        {
            ct.ThrowIfCancellationRequested();
            var archived = Path.GetDirectoryName(path) == Profile;
            var stem = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(archived ? stem[7..] : stem, "N", out var id) || id == Guid.Empty ||
                path != (archived ? Archive(id) : Prefix(id, false) + ".queue")) continue;
            try
            {
                var prefix = Prefix(id, false);
                if (archived != LocalCopyScope.Vacant(prefix + ".queue") ||
                    !archived && !LocalCopyScope.Vacant(Archive(id))) continue;
                using var ticket = new TransferTicket(id, prefix, requireNewLease: true);
                if (!LocalCopyScope.Vacant(Prefix(id, true) + ".queue") &&
                    (!archived || LocalCopyPilot.ReadIntent(Profile, id, ct).Accepted)) continue;
                using var file = OpenLegacy(path);
                using var db = new LocalDatabase(path, ct, readOnly: true);
                ticket.ReadHeader(db);
                if (ticket.Header is not { State: SavedTransferState.Queued, Count: 1, Policy: null } job)
                    continue;
                var revision = FileRevision.ViewerVersion(file);
                if (revision.Length == 0) continue;
                var choice = new Candidate(job, Convert.ToHexString(SHA256.HashData(file)), revision, archived);
                BackgroundTransfers.CheckPair(Path.GetDirectoryName(Profile)!, job.FirstSource, choice.Target);
                result.Add(choice);
                if (result.Count == 64) break;
            }
            catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException
                or System.Text.Json.JsonException or ArgumentException) { }
        }
        return [.. result];
    }

    private static IDisposable HoldQueue(string path)
    {
        if (!LocalCopyScope.Vacant(Path.Combine(Ordinary, "local-copy.owner")))
            throw new InvalidDataException("The ordinary queue has a different owner.");
        return FileRevision.HoldCopyFolder(path);
    }

    private static FileStream OpenLegacy(string path)
    {
        RequireNoSidecars(path);
        return LocalCopyMigration.OpenTicket(path);
    }

    private static void RequireNoSidecars(string path)
    {
        foreach (var suffix in new[] { "-journal", "-wal", "-shm" })
            if (!LocalCopyScope.Vacant(path + suffix)) throw new IOException("The saved database needs recovery.");
    }

    internal static Review Prepare(Candidate choice, CancellationToken ct) =>
        Check(choice, null, ct, null);

    internal static Guid TransferOwnership(Review reviewed, CancellationToken ct, Action<string>? checkpoint = null) =>
        Check(reviewed.Selection, reviewed, ct, checkpoint).Selection.Job.Id;

    private sealed record Tickets(TransferTicket Legacy, string Ordinary, string Archived, string Proposal);

    private static T WithTickets<T>(Candidate choice, CancellationToken ct, Func<Tickets, T> action)
    {
        ct.ThrowIfCancellationRequested();
        using var mode = WriterModeGate.EnterBackground();
        BackgroundTransfers.RequireProfile(Profile);
        var id = choice.Job.Id;
        if (id == Guid.Empty) throw new InvalidDataException("Expected a saved transfer ID.");
        var oldPrefix = Prefix(id, false);
        var newPrefix = Prefix(id, true);
        using var ordinary = HoldQueue(Path.GetDirectoryName(oldPrefix)!);
        using var background = FileRevision.HoldCopyFolder(Path.GetDirectoryName(newPrefix)!);
        using var legacy = new TransferTicket(id, oldPrefix, requireNewLease: true);
        using var next = new TransferTicket(id, newPrefix, requireNewLease: true);
        var path = oldPrefix + ".queue";
        var archive = Archive(id);
        var proposal = newPrefix + ".queue";
        if (choice.Archived != LocalCopyScope.Vacant(path) || choice.Archived == LocalCopyScope.Vacant(archive)
            || !choice.Archived && !LocalCopyScope.Vacant(proposal))
            throw new IOException("The saved transfer already changed owners. Refresh the list.");
        RequireNoSidecars(path);
        RequireNoSidecars(archive);
        RequireNoSidecars(proposal);
        using (var index = new LocalDatabase(Path.Combine(Path.GetDirectoryName(newPrefix)!, "copy-index.db"), ct, readOnly: true))
        using (var check = index.Prepare("SELECT 1 FROM changes WHERE operation=? LIMIT 1"))
            if (check.Bind(1, id.ToString("N")).Read()) throw new IOException("The engine already owns this operation.");

        BackgroundTransfers.CheckPair(Path.GetDirectoryName(Profile)!, choice.Job.FirstSource, choice.Target);
        return action(new(legacy, path, archive, proposal));
    }

    private static Review Check(Candidate choice, Review? approved, CancellationToken ct, Action<string>? checkpoint) =>
        WithTickets(choice, ct, tickets => CheckTransfer(tickets, choice, approved, ct, checkpoint));

    // No source or destination I/O. The user may be returning this record
    // precisely because one of the drives has gone away. Restoring the
    // original ticket preserves its folder binding and does not run it.
    internal static Guid ReturnUnaccepted(Candidate choice, CancellationToken ct, Action<string>? checkpoint = null)
    {
        if (!choice.Archived) throw new InvalidOperationException("Select an interrupted handoff.");
        return WithTickets(choice, ct, tickets =>
        {
            var (legacy, path, archive, proposal) = tickets;
            var job = choice.Job;
            var savedFolder = job.ChosenFolder ?? new TransferTarget(job.Destination, "", "");
            var original = LocalCopyMigration.Inspect(legacy, archive, job.FirstSource, choice.Target, savedFolder, job.Move);
            if (legacy.Header != job || original.Hash != choice.Hash || original.Revision != choice.TicketRevision)
                throw new IOException("The archived job changed. Reopen the list.");

            if (!LocalCopyScope.Vacant(proposal))
            {
                string revision;
                using (var file = OpenLegacy(proposal))
                {
                    var draft = LocalCopyPilot.ReadIntent(Profile, job.Id, ct);
                    if (!draft.IsUnacceptedHandoff(job.FirstSource, choice.Target, job.Move))
                        throw new IOException("The engine proposal changed or was already accepted.");
                    revision = FileRevision.ViewerVersion(file);
                }
                ct.ThrowIfCancellationRequested();
                // A crash here leaves only an inert draft and an archived
                // original. Recovery can repeat this step without submitting.
                FileRevision.MoveConfirmed(proposal,
                    Path.Combine(Profile, $"withdrawn-{job.Id:N}-{Guid.NewGuid():N}.saved"), revision);
            }
            checkpoint?.Invoke("withdrawn");
            ct.ThrowIfCancellationRequested();
            RequireNoSidecars(path);
            RequireNoSidecars(archive);
            if (!LocalCopyScope.Vacant(proposal)) throw new IOException("The engine proposal was replaced.");
            FileRevision.MoveConfirmed(archive, path, original.Revision);
            checkpoint?.Invoke("returned");
            using var restored = OpenLegacy(path);
            if (Convert.ToHexString(SHA256.HashData(restored)) != choice.Hash)
                throw new InvalidDataException("Cannot confirm the restored queue record. Review the ordinary queue.");
            return job.Id;
        });
    }

    private static Review CheckTransfer(Tickets tickets, Candidate choice, Review? approved, CancellationToken ct,
        Action<string>? checkpoint)
    {
        var (legacy, path, archive, proposal) = tickets;
        var id = choice.Job.Id;
        var source = choice.Job.FirstSource;
        var target = choice.Target;
        var output = choice.Job.Destination;
        LocalCopyScope.RequireSelectable(source, target);
        using var parents = LocalCopyScope.Hold(Profile, Path.GetDirectoryName(source)!, output);
        using var input = FileRevision.OpenOrdinaryFile(source);
        if (!FileRevision.IsPlainInventoryFile(input.SafeFileHandle) || !LocalCopyScope.Vacant(target))
            throw new IOException("Choose one ordinary file and a vacant destination.");
        var reviewed = new Review(choice, FileRevision.ViewerVersion(input), TransferParents.Read(source, target));
        if (reviewed.Revision.Length == 0 || approved is not null && approved != reviewed)
            throw new IOException("The source or one of its folders changed. Review the transfer again.");
        LocalCopyPilot.RequireSelectedSource(input, source, target,
            choice.Job.Move ? reviewed.Revision : null, reviewed.VerifiedMove);
        var original = choice.Archived ? archive : path;
        using (OpenLegacy(original)) { }
        var evidence = LocalCopyMigration.Inspect(legacy, original, source, target,
            FileRevision.CheckTransferFolder(output), choice.Job.Move);
        if (legacy.Header != choice.Job || evidence.Hash != choice.Hash || evidence.Revision != choice.TicketRevision)
            throw new IOException("The queued transfer changed. Reopen the list.");
        if (!LocalCopyScope.Vacant(proposal)) VerifyProposal(reviewed, ct);
        if (approved is null) return reviewed;

        ct.ThrowIfCancellationRequested();
        checkpoint?.Invoke("before-archive");
        if (!choice.Archived) FileRevision.MoveConfirmed(path, archive, evidence.Revision);
        using var saved = OpenLegacy(archive);
        if (Convert.ToHexString(SHA256.HashData(saved)) != choice.Hash)
            throw new InvalidDataException("Cannot verify the original database after handoff.");
        checkpoint?.Invoke("archived");
        if (LocalCopyScope.Vacant(proposal))
        {
            var draft = Path.Combine(Profile, $"proposal-{id:N}-{Guid.NewGuid():N}.tmp");
            LocalCopyPilot.CreateBackgroundProposal(draft, id, source, target,
                reviewed.Revision, reviewed.Parents, choice.Job.Move);
            checkpoint?.Invoke("prepared");
            FileRevision.MoveConfirmed(draft, proposal, FileRevision.Read(draft));
        }
        checkpoint?.Invoke("published");
        VerifyProposal(reviewed, ct);
        return reviewed;
    }

    private static void VerifyProposal(Review review, CancellationToken ct)
    {
        var job = review.Selection.Job;
        using var file = LocalCopyMigration.OpenTicket(Prefix(job.Id, true) + ".queue");
        review.RequireProposal(LocalCopyPilot.ReadIntent(Profile, job.Id, ct));
    }
}
