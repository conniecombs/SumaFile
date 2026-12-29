using System.Globalization;
using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// Mirror local_copy/store/swap.rs without touching either volume. Completed
// exchanges require three steps for each publication, including Undo/Redo.
// A stopped worker may have written a prefix of one further exchange.
internal static class TransferExchangeLedger
{
    internal sealed record Pair(string Original, string Replacement);

    internal static Pair? Read(LocalDatabase db, string proposal, string source, string original,
        string? published, string? stagedIdentity, IReadOnlyList<string> actions, bool verifiedMove, bool interrupted)
    {
        var required = published is null ? 0 : actions.Count + 1;
        var allowed = interrupted ? required + 1 : required;
        Pair? prior = null;
        var step = 0;
        using var rows = db.Prepare("""
            SELECT version,phase,original,replacement,checksum,
                typeof(version)='integer' AND typeof(phase)='text' AND typeof(original)='text'
                AND typeof(replacement)='text' AND typeof(checksum)='text'
            FROM replacement_steps
            ORDER BY version, CASE phase WHEN 'prepared' THEN 0 WHEN 'parked' THEN 1 ELSE 2 END
            """);
        while (rows.Read())
        {
            int version = step / 3;
            var phase = (step % 3) switch { 0 => "prepared", 1 => "parked", _ => "published" };
            var pair = new Pair(rows.Text(2), rows.Text(3));
            if (version >= allowed || rows.Int(5) != 1 || rows.Long(0) != version || rows.Text(1) != phase ||
                !LocalCopyPilot.SameMovedFile(original, pair.Original) ||
                !LocalCopyPilot.SameMovedFile(published ?? prior?.Replacement ?? pair.Replacement, pair.Replacement) ||
                rows.Text(4) != LocalCopyPilot.Checksum("replace-step-v1", proposal, version.ToString(CultureInfo.InvariantCulture),
                    phase, pair.Original, pair.Replacement))
                throw new InvalidDataException("Damaged replacement step.");

            if (prior is null)
            {
                var input = TransferStageEvidence.FileIdentity(source);
                var existing = TransferStageEvidence.FileIdentity(original);
                var output = TransferStageEvidence.FileIdentity(pair.Replacement);
                if (pair.Original != original || output != stagedIdentity || input == output || existing == output ||
                    (verifiedMove ? !LocalCopyPilot.VerifiedPublication(source, pair.Replacement) ||
                        published is not null && published != pair.Replacement : input == existing))
                    throw new InvalidDataException("Replacement publication differs from its staging evidence.");
            }
            else if (!Follows(prior, pair, phase, version % 2 == 1))
                throw new InvalidDataException("Inconsistent replacement transition.");

            if (phase == "published" && version < required &&
                pair.Replacement != (version == 0 ? published : actions[version - 1]))
                throw new InvalidDataException("Replacement journal and history disagree.");
            step++;
            prior = pair;
        }
        if (step < 3 * required) throw new InvalidDataException("Missing replacement step.");
        return prior;
    }

    // The object that stays in place cannot even change its change time.
    private static bool Follows(Pair prior, Pair current, string phase, bool undo) => phase switch
    {
        "prepared" => current == prior,
        "parked" when undo => current.Original == prior.Original,
        "published" when !undo => current.Original == prior.Original,
        _ => current.Replacement == prior.Replacement,
    };
}
