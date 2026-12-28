using System.Text.Json;
using System.Text.Json.Serialization;
using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// Read only the command formats the trial claims it understands. The trial
// process receives a digest, never a settings path, command or plugin grant.
internal static class PilotSettingsCheckpoint
{
    private static readonly JsonSerializerOptions LayoutFormat = new()
    {
        PropertyNameCaseInsensitive = true, AllowDuplicateProperties = false, MaxDepth = 16,
        RespectNullableAnnotations = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    internal static void Verify(string path, CancellationToken ct)
    {
        using var db = LocalDatabase.OpenCheckpoint(path, ct);
        db.Execute("PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;");
        if (db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='settings' AND rootpage>0") != 1)
            throw new InvalidDataException("Unrecognized settings database.");
        if (Value(db, KeyboardShortcutMap.SettingsKey) is { } bindings)
            _ = KeyboardShortcutExportDocument.FromJson(bindings);
        if (Value(db, CommandSurfaceLayout.SettingsKey) is not { } json) return;
        try
        {
            var layout = JsonSerializer.Deserialize<CommandSurfaceLayout>(json, LayoutFormat);
            if (layout is null || layout.Version is < 1 or > CommandSurfaceLayout.CurrentVersion)
                throw new InvalidDataException("The saved command layout requires a compatible reader.");
            // The desktop tolerates invalid entries by replacing them with
            // defaults. Trial readiness must not rely on that fallback. The
            // serializer enforces property nullability, but not list items.
            if (layout.PrimaryToolbar.Any(item => item is null)
                || layout.OfferedPrimaryItems.Any(id => id is null)
                || layout.OfferedMenuItems.Any(id => id is null)
                || layout.ContextMenus.Values.Any(entries => entries is null || Damaged(entries)))
                throw new InvalidDataException("The saved command layout contains missing entries.");
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("The saved command layout is damaged.", e);
        }
    }

    private static bool Damaged(List<ContextMenuLayoutEntry> entries) =>
        entries.Any(entry => entry is null || entry.Children is { } children && Damaged(children));

    private static string? Value(LocalDatabase db, string key)
    {
        using var row = db.Prepare("""
            SELECT CASE WHEN typeof(value)='text' AND length(CAST(value AS BLOB)) BETWEEN 1 AND 1048576
                         AND instr(value,char(0))=0 THEN value END FROM settings WHERE key=? LIMIT 2
            """);
        row.Bind(1, key);
        if (!row.Read()) return null;
        if (row.String(0) is not { } value || row.Read())
            throw new InvalidDataException("Invalid command settings.");
        return value;
    }
}
