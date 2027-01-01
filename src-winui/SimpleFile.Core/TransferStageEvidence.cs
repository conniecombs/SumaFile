using System.Text;
using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// Check the persisted staging name lexically. A stopped operation may be
// on a disconnected device. This reader never opens the represented file.
internal sealed record TransferStageEvidence(string StagingPath, string Identity)
{
    internal static TransferStageEvidence? Read(LocalDatabase db, string intent, string destination, bool replace)
    {
        using var row = db.Prepare("""
            SELECT intent_digest,path,file_id,(SELECT id FROM proposal),
                typeof(intent_digest)='text' AND typeof(path)='text' AND typeof(file_id)='text'
            FROM copy_stage
            """);
        if (!row.Read()) return null;
        var stage = new TransferStageEvidence(row.Text(1), row.Text(2));
        if (row.Int(4) != 1 || row.Text(0) != intent || stage.Identity.Split('.') is not [var volume, var file]
            || !Hex(volume) || !Hex(file) || file == "0" || !stage.SameTarget(destination, replace ? row.Text(3) : null)
            || row.Read())
            throw new InvalidDataException("Invalid staging record.");
        return stage;
    }

    internal static string FileIdentity(string revision)
    {
        var fields = revision.Split('.');
        if (fields.Length != 6 || fields[1] == "0" || !fields.All(Hex))
            throw new InvalidDataException("Missing publication identity.");
        return fields[0] + "." + fields[1];
    }

    private static bool Hex(string part) =>
        part.Length is > 0 and <= 32 && part.All(char.IsAsciiHexDigitLower);

    private bool SameTarget(string destination, string? replace)
    {
        var folder = Path.GetDirectoryName(destination);
        if (folder is null || Path.GetDirectoryName(StagingPath) != folder) return false;
        var target = replace is null ? Path.GetFileName(destination) : $".sumafile-{replace}.ready";
        var leaf = Path.GetFileName(StagingPath);
        // staging.rs adds a salted pass hash. The pass isn't in the ticket,
        // so only its shape is checked. Long leaves are shortened at a rune
        // boundary to fit both UTF-8 and UTF-16 with room for ".state".
        const string suffix = ".sumafile-partial";
        const int keyLength = 16;
        var split = leaf.Length - suffix.Length - keyLength - 1;
        if (split < 2 || !leaf.StartsWith('.') || !leaf.EndsWith(suffix, StringComparison.Ordinal)
            || leaf[split] != '.' || !Hex(leaf.Substring(split + 1, keyLength))) return false;
        var limit = 255 - 2 - keyLength - suffix.Length - ".state".Length;
        if (Encoding.UTF8.GetByteCount(target) <= limit) return leaf[1..split] == target;
        int bytes = 1, length = 0; // reserved '~'
        foreach (var rune in target.EnumerateRunes())
        {
            if ((bytes += rune.Utf8SequenceLength) > limit) break;
            length += rune.Utf16SequenceLength;
        }
        return leaf[1..split] == target[..length] + "~";
    }
}
