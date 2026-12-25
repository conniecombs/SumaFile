using System.Security.Cryptography;
using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

internal sealed partial class PilotInstallation
{
    private PilotSelection SealProfiles(PilotSelection state, CancellationToken ct)
    {
        var evidence = state.Evidence.Select((owner, i) => owner with
        {
            StateDigest = ReadProfile(Profile(state.Members[i]), owner, ct),
        }).ToArray();
        return state with { Evidence = evidence };
    }

    private void CheckProfiles(PilotSelection state, CancellationToken ct)
    {
        for (int i = 0; i < state.Evidence.Length; i++)
        {
            var owner = state.Evidence[i];
            if (ReadProfile(Profile(state.Members[i]), owner, ct) != owner.StateDigest)
                throw new InvalidDataException("A profile changed while fenced.");
        }
    }

    private static string ReadProfile(string profile, PilotEvidence owner, CancellationToken ct)
    {
        var queue = Path.Combine(profile, "transfer-queue");
        using var pin = FileRevision.HoldFolder(queue, FileRevision.Read(queue));
        var files = Directory.EnumerateFileSystemEntries(queue).Take(8194).Order(StringComparer.Ordinal).ToArray();
        if (files.Length > 8193) throw new InvalidDataException("Unbounded queue.");
        // Opening a WAL database can create shared memory even with a read-only
        // connection. Require a clean checkpoint before opening any database.
        if (files.Any(path => path.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith("-journal", StringComparison.OrdinalIgnoreCase)) ||
            Directory.EnumerateFileSystemEntries(profile, "copy-history.db-*").Any())
            throw new InvalidDataException("A database checkpoint is incomplete.");
        var tickets = files.ToHashSet(StringComparer.Ordinal);
        var identities = new List<string>();
        var stamps = new List<string>();
        long remaining = 128L * 1024 * 1024;
        var catalog = false;
        foreach (var path in files)
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(path);
            using var file = FileRevision.OpenOrdinaryFile(path);
            if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || (remaining -= file.Length) < 0)
                throw new InvalidDataException("Unsupported ticket file.");
            if (name == "copy-index.db")
            {
                using var db = new LocalDatabase(path, ct, readOnly: true);
                if (db.Scalar("PRAGMA user_version") != 1 || db.Scalar("SELECT high_water FROM profile WHERE id=1") != owner.CatalogWatermark ||
                    db.Scalar("SELECT version FROM profile WHERE id=1") != owner.AdmissionVersion ||
                    db.Scalar("SELECT frozen FROM profile WHERE id=1") != 1 || db.Scalar("SELECT count(*) FROM pending") != 0)
                    throw new InvalidDataException("Catalog and engine watermarks differ.");
                catalog = true;
            }
            // Rust leaves the zero-byte lease name behind. A live exclusive
            // lease would have refused the read handle above.
            else if (name.EndsWith(".busy", StringComparison.Ordinal) && file.Length == 0 &&
                Guid.TryParseExact(name[..^5], "N", out var lease) && name == $"{lease:N}.busy" &&
                tickets.Contains(Path.ChangeExtension(path, ".queue"))) { }
            else if (name.EndsWith(".queue", StringComparison.Ordinal) &&
                Guid.TryParseExact(name[..^6], "N", out var id) && name == $"{id:N}.queue")
            {
                using var db = new LocalDatabase(path, ct, readOnly: true);
                using var proposal = db.Prepare("SELECT id,accepted FROM proposal");
                if (db.Scalar("PRAGMA user_version") != 4 ||
                    !proposal.Read() || proposal.Text(0) != id.ToString("N") || proposal.Int(1) != 1 || proposal.Read())
                    throw new InvalidDataException("Unknown or pending ticket.");
                identities.Add(id.ToString("N"));
            }
            else throw new InvalidDataException("Unclassified queue entry.");
            stamps.Add(name + "." + Convert.ToHexString(SHA256.HashData(file)));
        }
        if (!catalog || Fingerprint(identities) != owner.AcceptedSet)
            throw new InvalidDataException("Captured work does not match the queue.");
        // Preserve passive user state. No recovery, projection, schema writes
        // or backup restoration are permitted while testing a generation.
        foreach (var name in new[] { "copy-history.db", PilotWorkspaceCheckpoint.FileName, "local-copy.owner" })
        {
            var path = Path.Combine(profile, name);
            try { _ = File.GetAttributes(path); }
            catch (FileNotFoundException) when (name != "local-copy.owner") { continue; }
            using var file = FileRevision.OpenOrdinaryFile(path);
            if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || (remaining -= file.Length) < 0)
                throw new InvalidDataException("Unsupported state file.");
            stamps.Add(name + "." + Convert.ToHexString(SHA256.HashData(file)));
        }
        return Fingerprint(stamps);
    }
}
