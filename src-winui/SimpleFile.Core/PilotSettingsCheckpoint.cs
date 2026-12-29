using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// Read the closed database without starting the ordinary service. The trial
// process receives a digest, never a settings path, command or plugin grant.
internal static class PilotSettingsCheckpoint
{
    internal static void Verify(string path, CancellationToken ct)
    {
        using var db = LocalDatabase.OpenCheckpoint(path, ct);
        if (db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='settings' AND rootpage>0") != 1)
            throw new InvalidDataException("Unrecognized settings database.");
        UpdateProfileSettings.Verify(UpdateProfileSettings.Keys.ToDictionary(key => key, key => Value(db, key)));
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
