using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// Use the actual desktop readers before activation, without a normal
// service, migration, repair, defaults or plugin initialization.
internal static class UpdateSettingsCheckpoint
{
    internal static void Verify(string path, CancellationToken ct)
    {
        using var db = LocalDatabase.OpenCheckpoint(path, ct);
        Read(db);
    }

    // The new service resolves any legacy metadata location and passes
    // it via the existing private process override. Never search for a
    // second database or create missing WAL sidecars during this check.
    internal static string Digest(string path, CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(path);
        if (folder is null || !Path.IsPathFullyQualified(path) || path != Path.GetFullPath(path) ||
            !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' ||
            new DriveInfo(path[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException("Invalid settings checkpoint location.");
        SyncPaths.VerifyRoot(folder);
        using var directory = FileRevision.HoldCopyFolder(folder);
        using var main = Pin(path);
        using var wal = Sidecar("-wal");
        using var shm = Sidecar("-shm");
        if (!LocalCopyScope.Vacant(path + "-journal") || wal is { Length: > 0 } && shm is null)
            throw new InvalidDataException("Incomplete settings checkpoint.");
        using var db = wal is { Length: > 0 }
            ? new LocalDatabase(path, ct, readOnly: true)
            : LocalDatabase.OpenCheckpoint(path, ct);
        db.Execute("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;");
        return UpdateWorkspaceCheckpoint.Digest(Read(db));

        FileStream? Sidecar(string suffix) => LocalCopyScope.Vacant(path + suffix) ? null : Pin(path + suffix);
    }

    private static FileStream Pin(string path)
    {
        var file = FileRevision.OpenOrdinaryFile(path);
        try
        {
            if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle))
                throw new InvalidDataException("Unsupported settings checkpoint file.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private static Dictionary<string, string?> Read(LocalDatabase db)
    {
        if (db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='settings' AND rootpage>0") != 1)
            throw new InvalidDataException("Unrecognized settings database.");
        var settings = UpdateProfileSettings.Keys.ToDictionary(key => key, key => Value(db, key));
        UpdateProfileSettings.Verify(settings);
        return settings;
    }

    private static string? Value(LocalDatabase db, string key)
    {
        using var row = db.Prepare("""
            SELECT CASE WHEN typeof(value)='text' AND length(CAST(value AS BLOB))<=?
                         AND instr(value,char(0))=0 THEN value END FROM settings WHERE key=? LIMIT 2
            """);
        row.Bind(1, UpdateProfileSettings.MaxBytes).Bind(2, key);
        if (!row.Read()) return null;
        if (row.String(0) is not { } value || row.Read())
            throw new InvalidDataException("Invalid update settings.");
        return value;
    }
}
