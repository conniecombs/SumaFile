using System.Security.Cryptography;
using System.Text;
using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// Explicit handoff of a single unstarted legacy copy into the existing
// single-ticket service protocol. Only the service can subsequently accept it.
internal static class LocalCopyMigration
{
    internal static void Upgrade(string profile, Guid id, string name, Action<string>? checkpoint = null)
    {
        LocalCopyPilot.RequireProfile(profile);
        if (id == Guid.Empty || !SyncPaths.ValidPart(name))
            throw new InvalidDataException("Choose the queued operation ID and a single file name.");
        var root = Path.GetDirectoryName(profile)!;
        var source = Path.Combine(root, "input", name);
        var destination = Path.Combine(root, "output", name);
        var prefix = new TransferQueueStore(profile).TicketPrefix(id);
        var path = prefix + ".queue";
        var queue = Path.GetDirectoryName(path)!;
        var archive = Path.Combine(profile, $"legacy-{id:N}.saved");
        var owner = Path.Combine(profile, "local-copy.owner");
        using var rootPin = FileRevision.HoldFolder(root, FileRevision.Read(root));
        using var profilePin = FileRevision.HoldFolder(profile, FileRevision.Read(profile));
        using var queuePin = FileRevision.HoldFolder(queue, FileRevision.Read(queue));
        var input = Path.GetDirectoryName(source)!;
        var output = Path.GetDirectoryName(destination)!;
        using var inputPin = FileRevision.HoldFolder(input, FileRevision.Read(input));
        using var outputPin = FileRevision.HoldFolder(output, FileRevision.Read(output));
        using var file = FileRevision.OpenOrdinaryFile(source);
        var revision = FileRevision.ViewerVersion(file);
        var folder = FileRevision.CheckTransferFolder(output);
        if (revision.Length == 0 || !FileRevision.IsPlainInventoryFile(file.SafeFileHandle)
            || folder.Identity.Length == 0 || Exists(destination))
            throw new InvalidDataException("Expected one ordinary input file and a vacant destination.");

        // A pre-existing .busy (including a link or a live lease) is never
        // ours to remove. Native writers also check the owner after leasing.
        using var ticket = new TransferTicket(id, prefix, requireNewLease: true);
        void CheckExclusive()
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(profile))
                if (entry != queue && entry != owner && entry != archive)
                    throw new InvalidDataException("This is not an isolated copy profile.");
            foreach (var entry in Directory.EnumerateFileSystemEntries(queue))
                if (entry != path && entry != prefix + ".busy")
                    throw new InvalidDataException("Another ticket, lease or journal prevents migration.");
        }
        CheckExclusive();
        var archived = Exists(archive);
        var fenced = Exists(owner);
        if (archived && !fenced) throw new InvalidDataException("The saved ticket has no migration owner.");
        var original = Inspect(ticket, archived ? archive : path, source, destination, folder, move: false);
        var operation = id.ToString("N");
        var binding = string.Join('\0', "queued-copy-v1", profile, operation, original.Hash, source, revision,
            destination, folder.Resolved, folder.Identity);
        var marker = Encoding.ASCII.GetBytes(operation + "!legacy!" +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(binding))));
        using var gate = fenced ? FileRevision.OpenMigrationOwner(owner) : PublishFence(owner, marker, CheckExclusive);
        if (fenced)
        {
            if (gate.Length != marker.Length && gate.Length != operation.Length)
                throw new InvalidDataException("This profile belongs to another owner.");
            var bytes = new byte[gate.Length];
            gate.ReadExactly(bytes);
            if (!bytes.AsSpan().SequenceEqual(marker.AsSpan(0, bytes.Length)))
                throw new InvalidDataException("The migration request or original evidence changed.");
            // A published owner may never be used to reconstruct a lost ticket.
            if (bytes.Length == operation.Length && !(archived && Exists(path)))
                throw new InvalidDataException("Missing evidence for the published copy.");
        }
        CheckExclusive();
        checkpoint?.Invoke("legacy-fenced");

        // Retain every byte of the old database outside the runnable queue.
        // The service requires an isolated v4 schema with no legacy tables.
        if (!archived)
            FileRevision.MoveConfirmed(path, archive, original.Revision);
        using var saved = FileRevision.OpenOrdinaryFile(archive);
        if (!FileRevision.IsPlainInventoryFile(saved.SafeFileHandle) ||
            Convert.ToHexString(SHA256.HashData(saved)) != original.Hash)
            throw new InvalidDataException("The legacy ticket changed during handoff.");
        checkpoint?.Invoke("legacy-archived");

        if (!Exists(path))
        {
            // A partial SQLite file must never appear under a runnable name.
            var stage = Path.Combine(root, $".legacy-{Guid.NewGuid():N}.tmp");
            LocalCopyPilot.CreateProposal(stage, operation, source, destination);
            FileRevision.MoveConfirmed(stage, path, FileRevision.Read(stage));
        }
        using var proposal = OpenTicket(path);
        using (var db = new LocalDatabase(path, readOnly: true))
        {
            // Do not unlock the owner for an altered v4 database even when
            // its proposal row still matches the original paths.
            if (db.Scalar("PRAGMA user_version") != 4 ||
                db.Scalar("SELECT count(*) FROM sqlite_schema") != 2 ||
                db.Scalar("SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='proposal'") != 1 ||
                db.Scalar("SELECT count(*) FROM sqlite_schema WHERE type='index' AND name='sqlite_autoindex_proposal_1'") != 1 ||
                db.Scalar("SELECT count(*) FROM proposal WHERE accepted=0 AND typeof(accepted)='integer'") != 1 ||
                LocalCopyPilot.ReadProposal(profile, id, default) != (source, destination, false))
                throw new InvalidDataException("Expected the original, unaccepted proposal.");
        }
        checkpoint?.Invoke("legacy-proposed");
        CheckExclusive();
        if (Exists(destination)) throw new IOException("The copy destination is now occupied.");
        if (gate.Length != operation.Length)
        {
            // Truncate the suffix after the proposal commit. The remaining
            // GUID is the original, already flushed single-ticket binding.
            gate.SetLength(operation.Length);
            gate.Flush(flushToDisk: true);
        }
        checkpoint?.Invoke("legacy-bound");
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
    }

    private static FileStream PublishFence(string owner, byte[] marker, Action checkExclusive)
    {
        var root = Path.GetDirectoryName(Path.GetDirectoryName(owner)!)!;
        var temp = Path.Combine(root, $".legacy-{Guid.NewGuid():N}.tmp");
        var writer = FileRevision.CreateReport(temp);
        try
        {
            writer.Write(marker);
            writer.Flush(flushToDisk: true);
            FileRevision.RenameHeld(writer.SafeFileHandle, temp, owner);
            // If another legacy reserve won before the fence, withdraw our
            // own marker by handle before touching either queue record.
            checkExclusive();
            return writer;
        }
        catch
        {
            FileRevision.DiscardReport(writer.SafeFileHandle, temp);
            writer.Dispose();
            throw;
        }
    }

    internal static FileStream OpenTicket(string path)
    {
        var file = FileRevision.OpenOrdinaryFile(path);
        try
        {
            Span<byte> header = stackalloc byte[20];
            // A WAL reader could create sidecars even on a nominally
            // read-only connection. Check before opening SQLite.
            if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || file.Length is < 100 or > 1024 * 1024)
                throw new InvalidDataException("Unsupported saved transfer file.");
            file.ReadExactly(header);
            if (header[18] != 1 || header[19] != 1)
                throw new InvalidDataException("Expected a checkpointed rollback-journal ticket.");
            file.Position = 0;
            using var db = new LocalDatabase(path, readOnly: true);
            using var verify = db.Prepare("PRAGMA quick_check");
            if (!verify.Read() || verify.Text(0) != "ok" || verify.Read())
                throw new InvalidDataException("The saved transfer database needs review.");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    internal static (string Revision, string Hash) Inspect(TransferTicket ticket, string path,
        string source, string destination, TransferTarget folder, bool move)
    {
        using var file = OpenTicket(path);
        using var db = new LocalDatabase(path, readOnly: true);
        var version = db.Scalar("PRAGMA user_version");
        if (version is not (1 or 2) ||
            db.Scalar("SELECT count(*) FROM sqlite_schema") != version + 1 ||
            db.Scalar("SELECT count(*) FROM sqlite_schema WHERE type='table' AND name IN ('job','items')") != 2 ||
            db.Scalar("SELECT count(*) FROM sqlite_schema WHERE type='table' AND name='folder'") != version - 1 ||
            db.Scalar("SELECT count(*) FROM items") != 1)
            throw new InvalidDataException("Expected a single queued version 1 or 2 transfer. Sync reviews stay in the original queue.");
        ticket.RequireQueuedTransfer(db, source, destination, folder, move);
        return (FileRevision.ViewerVersion(file), Convert.ToHexString(SHA256.HashData(file)));
    }
}

internal static partial class FileRevision
{
    internal static FileStream OpenMigrationOwner(string path)
    {
        var native = NativePath.Win32Path(path) ?? throw new IOException("Invalid migration owner path.");
        const uint readWrite = 0xc0000000, openExisting = 3, openReparsePoint = 0x00200000;
        var handle = CreateFileW(native, readWrite, 0, IntPtr.Zero, openExisting, openReparsePoint, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !IsPlainInventoryFile(handle))
                throw new IOException("Cannot exclusively claim the migration owner.");
            return new FileStream(handle, FileAccess.ReadWrite, 1, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }
}
