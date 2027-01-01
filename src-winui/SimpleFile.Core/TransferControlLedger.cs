using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// A future command must not be mistaken for a retry of an old one. Match
// the engine's freeze/thaw, cancel, skip and optional pause command logs
// without installing the newer pause schema in an older catalog.
internal static class TransferControlLedger
{
    internal static void Verify(LocalDatabase db, long version, HashSet<string> skips)
    {
        if (db.Scalar("""
            SELECT count(*) FROM profile
            WHERE id=1 AND typeof(version)='integer' AND version BETWEEN 0 AND 4096
                AND typeof(frozen)='integer' AND frozen=version%2 AND version=(SELECT count(*) FROM commands)
            """) != 1 || db.Scalar("SELECT count(*) FROM profile") != 1)
            throw new InvalidDataException("Inconsistent admission state.");

        var pauses = db.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='pauses'") == 1;
        VerifyCommandView(db, version, pauses);
        if (db.Scalar("""
            SELECT EXISTS(SELECT 1 FROM commands
                WHERE typeof(expected)<>'integer' OR expected<0 OR expected>=(SELECT version FROM profile)
                    OR typeof(frozen)<>'integer' OR frozen<>1-expected%2)
                OR EXISTS(SELECT expected FROM commands GROUP BY expected HAVING count(*)<>1)
                OR EXISTS(SELECT 1 FROM cancellations c WHERE typeof(expected)<>'integer' OR expected<>1
                    OR NOT EXISTS(SELECT 1 FROM changes WHERE operation=c.operation AND phase=1))
                OR EXISTS(SELECT 1 FROM skips s WHERE typeof(version)<>'text' OR length(CAST(version AS BLOB))<>64
                    OR instr(version,char(0))<>0 OR version GLOB '*[^0-9a-f]*'
                    OR NOT EXISTS(SELECT 1 FROM changes WHERE operation=s.operation AND phase=2))
            """) != 0 || pauses && db.Scalar("""
            SELECT EXISTS(SELECT 1 FROM pauses p WHERE typeof(expected)<>'integer' OR expected NOT BETWEEN 0 AND 63
                OR typeof(paused)<>'integer' OR paused<>1-expected%2
                OR NOT EXISTS(SELECT 1 FROM changes WHERE operation=p.operation AND phase=1))
                OR EXISTS(SELECT operation FROM pauses GROUP BY operation
                    HAVING count(*)<>max(expected)+1 OR min(expected)<>0 OR count(DISTINCT expected)<>count(*))
            """) != 0)
            throw new InvalidDataException("Invalid saved transfer command.");

        using var rows = db.Prepare("SELECT operation FROM skips");
        while (rows.Read())
            if (!skips.Add(rows.Text(0))) throw new InvalidDataException("Duplicate skip command.");

        if (db.Scalar("""
                SELECT EXISTS(SELECT id FROM used_commands WHERE typeof(id)<>'text' OR length(CAST(id AS BLOB))<>32
                        OR instr(id,char(0))<>0 OR id GLOB '*[^0-9a-f]*')
                    OR EXISTS(SELECT id FROM used_commands GROUP BY id HAVING count(*)<>1)
                """) != 0)
            throw new InvalidDataException("Conflicting transfer commands.");
    }

    // Checking only the current rows misses an empty ledger omitted from
    // the view. The engine uses this view to reject future duplicate IDs.
    private static void VerifyCommandView(LocalDatabase db, long version, bool pauses)
    {
        using var row = db.Prepare("SELECT sql FROM sqlite_master WHERE type='view' AND name='used_commands'");
        if (!row.Read()) throw new InvalidDataException("Missing transfer command view.");
        var sql = string.Join(' ', row.Text(0).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();
        const string prefix = "create view used_commands as ";
        var tables = new HashSet<string>(StringComparer.Ordinal) { "commands", "cancellations", "skips" };
        if (pauses) tables.Add("pauses");
        if (version % 2 == 0) tables.Add("history_actions");
        if (version >= 5) tables.Add("reviews");
        if (!sql.StartsWith(prefix, StringComparison.Ordinal) || !pauses && (version % 2 == 0 || version >= 5))
            throw new InvalidDataException("Unsupported transfer command view.");
        var selects = sql[prefix.Length..].Split(" union all ");
        if (selects.Length != tables.Count || !tables.All(name => selects.Contains("select id from " + name)))
            throw new InvalidDataException("Transfer command view does not match available ledgers.");
    }
}
