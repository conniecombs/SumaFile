using System.Runtime.InteropServices;
using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

public sealed record SyncVersion(long Id, string Root, string Relative, string Stored, DateTimeOffset Saved)
{
    public bool Unconfirmed { get; init; }
    public string Description => (Unconfirmed ? "Unconfirmed. Check the version folder  ·  " : "") + $"{Saved.LocalDateTime:g}  ·  {Path.Combine(Root, Relative)}";
}

/// <summary>Every fallback location is on the same side and below an ordinary, unlinked versions folder.</summary>
internal sealed partial class SyncVersions(LocalDatabase db, SyncPair pair, ISyncTransport transport, string run)
{
    private const string Pending = "pending:";
    internal static string NewRun() => FormattableString.Invariant($"{DateTime.UtcNow:yyyy-MM-dd HHmmss}Z-{Guid.NewGuid():N}");
    internal long Recycled { get; private set; }
    internal long Permanent { get; private set; }
    internal long Versioned { get; private set; }
    // Execution is serial at publication. This also captures the previous
    // file if applying the new one failed after the old one was retired.
    private string? _lastRetired;
    private SyncPreviousItem _lastOutcome;
    internal SyncPreviousItem? Previous(string relative) => _lastRetired == relative ? _lastOutcome : null;

    private void Retired(string relative, SyncPreviousItem outcome)
    {
        _lastRetired = relative;
        _lastOutcome = outcome;
        if (outcome == SyncPreviousItem.Versioned) Versioned++;
        else if (outcome == SyncPreviousItem.Recycled) Recycled++;
        else Permanent++;
    }

    internal static void Prepare(LocalDatabase db) => db.Execute("""
        CREATE TABLE IF NOT EXISTS versions (
          id INTEGER PRIMARY KEY,root TEXT NOT NULL,relative TEXT NOT NULL,stored TEXT UNIQUE NOT NULL,
          saved INTEGER NOT NULL,stamp TEXT NOT NULL,kind INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS by_version_date ON versions(saved);
        CREATE TABLE IF NOT EXISTS sync_stages (
          stage TEXT PRIMARY KEY,root TEXT NOT NULL,relative TEXT NOT NULL,stamp TEXT NOT NULL,source_stamp TEXT NOT NULL
        ) WITHOUT ROWID;
        """);

    internal static IReadOnlyList<SyncVersion> List(LocalDatabase db, SyncPair pair, long offset, string filter, string? run)
    {
        using var select = db.Prepare("""
            SELECT id,root,relative,stored,saved,stamp FROM versions WHERE root IN (?,?) AND instr(lower(relative),lower(?))>0
              AND instr(stored,?)=1
            ORDER BY saved DESC,id DESC LIMIT 101 OFFSET ?
            """);
        select.Bind(1, pair.Left).Bind(2, pair.Right).Bind(3, filter)
            .Bind(4, run is null ? "" : run + "\\").Bind(5, Math.Max(0, offset));
        var result = new List<SyncVersion>();
        while (select.Read())
            result.Add(new(select.Long(0), select.Text(1), select.Text(2), select.Text(3), DateTimeOffset.FromUnixTimeSeconds(select.Long(4)))
            {
                Unconfirmed = select.Text(5).Length == 0 || select.Text(5).StartsWith(Pending, StringComparison.Ordinal),
            });
        return result;
    }

    private static string StorePath(string root, string name) =>
        SyncPaths.Resolve(root, Path.Combine(SyncPaths.Versions, name), versions: true);

    internal static bool TryRunDate(string folder, out DateTime utc)
    {
        utc = default;
        return folder.Length == 51 && folder[18] == '-'
            && Guid.TryParseExact(folder.AsSpan(19), "N", out _)
            && DateTime.TryParseExact(folder.AsSpan(0, 18), "yyyy-MM-dd HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out utc);
    }

    private static string CheckedStored(string root, string relative, string name)
    {
        var separator = name.IndexOf('\\');
        if (separator < 0 || name[(separator + 1)..] != relative || !TryRunDate(name[..separator], out _))
            throw new InvalidDataException("Invalid sync version record.");
        return StorePath(root, name);
    }

    private static bool IsDirectory(SyncEntryKind kind) =>
        kind is SyncEntryKind.Directory or SyncEntryKind.DirectoryLink;

    private void RequireUnchanged(string root, string path, SyncStamp expected, long change = 0)
    {
        if (SyncPaths.Current(root, path, pair.IncludeHidden) != expected
            || change != 0 && FileRevision.ChangeTime(path) != change)
            throw new IOException($"Changed since the preview. Left in place. {path}");
    }

    internal void ReplacePermanentFile(Microsoft.Win32.SafeHandles.SafeFileHandle? held, string stage,
        string destination, string relative, bool allowed, Action beforeRetire)
    {
        if (!pair.Permanent || !allowed)
            throw new InvalidOperationException("Permanent removal requires explicit confirmation.");
        beforeRetire();
        FileRevision.RenameHeld(held, stage, destination, overwrite: true);
        Retired(relative, SyncPreviousItem.PermanentlyRemoved);
    }

    internal async Task RetireAsync(string root, string relative, SyncStamp expected, bool permanentAllowed, long change,
        Action? beforeRetire = null)
    {
        var path = SyncPaths.Resolve(root, relative);
        var original = FileRevision.Read(path);
        RequireUnchanged(root, path, expected, change);
        if (original.Length == 0) throw new IOException($"Could not identify the item. Left in place. {path}");
        if (!expected.Present) throw new IOException($"No reviewed item at {path}");
        if (expected.Directory && Directory.EnumerateFileSystemEntries(path).Any())
            throw new IOException($"Folder still contains items. Left in place. {path}");
        if (pair.Permanent)
        {
            if (!permanentAllowed) throw new InvalidOperationException("Permanent removal requires explicit confirmation.");
            beforeRetire?.Invoke();
            FileRevision.DeleteConfirmed(path, original, IsDirectory(expected.Kind));
            Retired(relative, SyncPreviousItem.PermanentlyRemoved);
            return;
        }

        var name = Path.Combine(run, relative);
        var saved = StorePath(root, name);
        SyncPaths.CheckParents(root, saved, create: true);
        var versions = Path.Combine(root, SyncPaths.Versions);
        try { File.SetAttributes(versions, File.GetAttributes(versions) | FileAttributes.Hidden); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        RequireUnchanged(root, path, expected, change);

        // The service or process can stop after the rename and before its
        // receipt. Save the exact recovery path before touching the original.
        using var add = db.Prepare("INSERT INTO versions(root,relative,stored,saved,stamp,kind) VALUES(?,?,?,?,?,?)");
        add.Bind(1, root).Bind(2, relative).Bind(3, name).Bind(4, DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            .Bind(5, Pending + original).Bind(6, (int)expected.Kind).Run();
        void ForgetPending()
        {
            using var remove = db.Prepare("DELETE FROM versions WHERE stored=?");
            remove.Bind(1, name).Run();
        }
        try
        {
            transport.Checkpoint(SyncCheckpoint.BeforeRetire);
            RequireUnchanged(root, path, expected, change);
            beforeRetire?.Invoke();
            string moved;
            if (expected.Directory)
            {
                // The tree may already exist because its children were versioned first.
                Directory.CreateDirectory(saved);
                SyncPaths.RequireDirectory(saved);
                moved = FileRevision.Read(saved);
                if (moved.Length == 0) throw new IOException($"Could not identify the versions folder. {saved}");
                FileRevision.DeleteConfirmed(path, original, directory: true);
            }
            else if (expected.Kind == SyncEntryKind.File && transport is ServiceSyncTransport
                && !NetworkPaths.Shared.IsNetwork(root) && new DriveInfo(root).DriveType == DriveType.Fixed
                && CreateHardLinkW(saved, path, IntPtr.Zero))
            {
                // Creating the hard link changes the file's change time. From
                // here on verify its metadata and the two names' identity.
                // Some "Recycle" providers silently delete permanently. Retain a
                // same-volume hard link until a concrete bin receipt is verified.
                var reserved = FileRevision.Read(saved);
                if (!SameAfterMove(original, reserved) || FileRevision.Read(path) != reserved)
                    throw new IOException($"The previous file changed. Check both copies. {path}");
                string? bin = null;
                try
                {
                    RequireUnchanged(root, path, expected);
                    bin = await transport.RecycleAsync(path).ConfigureAwait(false);
                }
                catch (Exception e) when (!SyncTransferHold.Disconnected(e)
                    && e is IOException or SimpleFile.Ipc.IpcException or UnauthorizedAccessException) { }

                moved = FileRevision.Read(saved);
                if (!SameAfterMove(original, moved))
                    throw new IOException($"Could not identify the saved version. Check the versions folder. {saved}");
                if (SyncPaths.Current(root, path).Present)
                {
                    RequireUnchanged(root, path, expected);
                    // The verified hard link already is a version on this volume.
                    // Keep it in place while removing only the reviewed name.
                    FileRevision.DeleteConfirmed(path, moved);
                    moved = FileRevision.Read(saved);
                    if (!SameAfterMove(original, moved))
                        throw new IOException($"The saved version changed. Check the versions folder. {saved}");
                }
                else if (!string.IsNullOrEmpty(bin) && FileRevision.Read(bin) == moved)
                {
                    FileRevision.DeleteConfirmed(saved, moved);
                    ForgetPending();
                    Retired(relative, SyncPreviousItem.Recycled);
                    return;
                }
            }
            else moved = FileRevision.MoveConfirmed(path, saved, original, IsDirectory(expected.Kind));

            // A watcher, another sync or an edit may replace the saved item
            // before the durable receipt. Never authorize restoring or expiring
            // the new occupant. Keep the original pending record for review.
            transport.Checkpoint(SyncCheckpoint.MovedToVersions);
            FileRevision.Require(saved, moved);
            using var finish = db.Prepare("UPDATE versions SET stamp=? WHERE stored=?");
            finish.Bind(1, moved).Bind(2, name).Run();
            Retired(relative, SyncPreviousItem.Versioned);
        }
        catch (Exception e) when ((e is IOException or UnauthorizedAccessException or OperationCanceledException)
            && e is not LocalDatabaseException && !SyncTransferHold.Disconnected(e))
        {
            try
            {
                // A missing or unreachable mount is inconclusive. Keep its receipt.
                if (SyncPaths.Current(root, path) == expected && !SyncPaths.Current(root, saved).Present)
                    ForgetPending();
            }
            catch (Exception check) when (check is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    // After a move the change time can differ. Only an explicit restore
    // may accept the same file ID, length, creation and last write times.
    // Prune never accepts an unconfirmed receipt.
    internal static bool SameAfterMove(string original, string current)
    {
        var before = original.Split('.');
        var after = current.Split('.');
        return before.Length == 6 && after.Length == 6 && before.Take(5).SequenceEqual(after.Take(5));
    }

    internal static string SavedFolder(LocalDatabase db, SyncStorage storage, SyncVersion version)
    {
        var pair = storage.Pair;
        using var select = db.Prepare("SELECT root,relative,stored FROM versions WHERE id=? AND root IN (?,?)");
        if (!select.Bind(1, version.Id).Bind(2, pair.Left).Bind(3, pair.Right).Read()
            || select.Text(0) != version.Root || select.Text(1) != version.Relative || select.Text(2) != version.Stored)
            throw new IOException("This version changed while the list was open. Refresh it and try again.");
        storage.VerifyRoot(version.Root);
        var saved = CheckedStored(version.Root, version.Relative, version.Stored);
        if (!SyncPaths.CheckParents(version.Root, saved)) throw new IOException("The saved folder is unavailable.");
        return Path.GetDirectoryName(saved)!;
    }

    internal static string Restore(LocalDatabase db, SyncStorage storage, long id, string? expectedStored)
    {
        var pair = storage.Pair;
        using var find = db.Prepare("SELECT root,relative,stored,stamp,kind FROM versions WHERE id=? AND root IN (?,?)");
        if (!find.Bind(1, id).Bind(2, pair.Left).Bind(3, pair.Right).Read()) throw new IOException("This version no longer exists.");
        if (expectedStored is not null && find.Text(2) != expectedStored)
            throw new IOException("This version changed while the list was open. Refresh it and try again.");
        var root = find.Text(0);
        var relative = find.Text(1);
        storage.VerifyRoot(root);
        var saved = CheckedStored(root, relative, find.Text(2));
        var kind = (SyncEntryKind)find.Int(4);
        if (!SyncPaths.CheckParents(root, saved)) throw new IOException("Could not reach the versions folder.");
        var path = SyncPaths.Resolve(root, relative);
        var stamp = find.Text(3);
        if (kind == SyncEntryKind.Directory) SyncPaths.RequireDirectory(saved);
        else if (stamp.StartsWith(Pending, StringComparison.Ordinal))
        {
            var current = FileRevision.Read(saved);
            if (!SameAfterMove(stamp[Pending.Length..], current) || current == FileRevision.Read(path))
                throw new IOException("The interrupted copy could not be identified. Open its folder and check it before restoring.");
            stamp = current;
        }
        else FileRevision.Require(saved, stamp);
        if (SyncPaths.Current(root, path).Present)
        {
            // Never overwrite a newer item during recovery.
            var suffix = $" (restored {DateTime.Now:yyyy-MM-dd HHmmss}-{Guid.NewGuid().ToString("N")[..6]})";
            path = Path.Combine(Path.GetDirectoryName(path)!, SyncPaths.WithSuffix(Path.GetFileName(path), suffix));
        }
        SyncPaths.CheckParents(root, path, create: true);
        if (kind == SyncEntryKind.Directory) Directory.CreateDirectory(path);
        else FileRevision.MoveConfirmed(saved, path, stamp, IsDirectory(kind));
        using var remove = db.Prepare("DELETE FROM versions WHERE id=?");
        remove.Bind(1, id).Run();
        return path;
    }

    internal void Prune(CancellationToken token)
    {
        PruneStages(token);
        using var old = db.Prepare("""
            SELECT id,root,relative,stored,stamp,kind FROM versions
            WHERE root IN (?,?) AND saved < ? ORDER BY id
            """);
        using var remove = db.Prepare("DELETE FROM versions WHERE id=?");
        old.Bind(1, pair.Left).Bind(2, pair.Right).Bind(3, DateTimeOffset.UtcNow.AddDays(-pair.RetentionDays).ToUnixTimeSeconds());
        while (old.Read())
        {
            token.ThrowIfCancellationRequested();
            var root = old.Text(1);
            try
            {
                var path = CheckedStored(root, old.Text(2), old.Text(3));
                if (!SyncPaths.CheckParents(root, path)) continue;
                var kind = (SyncEntryKind)old.Int(5);
                var revision = old.Text(4);
                if (revision.Length == 0 || revision.StartsWith(Pending, StringComparison.Ordinal)) continue;
                if (kind == SyncEntryKind.Directory)
                {
                    // Removing a child may have advanced the folder time. Check
                    // its stable identity and require the same empty folder at removal.
                    var current = FileRevision.Read(path);
                    FileRevision.RequireEmptyFolder(path, revision);
                    revision = current;
                }
                token.ThrowIfCancellationRequested();
                FileRevision.DeleteConfirmed(path, revision, IsDirectory(kind));
                remove.Bind(1, old.Long(0)).Run();
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && e is not LocalDatabaseException)
            {
                // Modified, busy or missing: leave that version alone.
            }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string link, string existing, IntPtr attributes);
}

public sealed partial class SyncPlan
{
    public static Task<IReadOnlyList<SyncVersion>> VersionsAsync(SyncPair pair, long offset = 0, string filter = "",
        string? profile = null, string? run = null, CancellationToken token = default) => Task.Run(() =>
    {
        using var plan = new SyncPlan(pair, profile);
        using var db = new LocalDatabase(plan._file, token);
        SyncVersions.Prepare(db);
        return SyncVersions.List(db, plan.Pair, offset, filter, run);
    }, token);

    public static Task<string> VersionFolderAsync(SyncPair pair, SyncVersion version, string? profile = null,
        CancellationToken token = default) => Task.Run(() =>
    {
        using var plan = new SyncPlan(pair, profile);
        using var db = new LocalDatabase(plan._file, token);
        return SyncVersions.SavedFolder(db, plan._storage, version);
    }, token);

    public static Task<string> RestoreAsync(SyncPair pair, long versionId, string? profile = null, string? expectedStored = null) => Task.Run(() =>
    {
        using var plan = new SyncPlan(pair, profile);
        using var db = new LocalDatabase(plan._file);
        SyncVersions.Prepare(db);
        return SyncVersions.Restore(db, plan._storage, versionId, expectedStored);
    });
}
