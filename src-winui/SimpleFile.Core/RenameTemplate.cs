using System.Globalization;
using System.Text;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed class RenameTemplate
{
    private readonly IReadOnlyList<FileTemplate.Part> _parts;

    public RenameTemplate(string? pattern)
    {
        if (pattern?.Length > 4096) throw new InvalidDataException("Use a template of up to 4,096 characters.");
        _parts = FileTemplate.Parse(string.IsNullOrEmpty(pattern) ? "{base}_{n}" : pattern, token =>
        {
            if (token is not ("base" or "stem" or "ext" or "name" or "parent" or "n" or "yyyy" or "mm" or "dd"
                or "hh" or "min" or "ss" or "date" or "time" or "modified" or "created" or "bytes" or "rating" or "note"))
                throw new InvalidDataException($"Unknown rename token {{{token}}}. Double a literal brace.");
        });
    }

    internal static string Counter(int index, AdvancedRenamePlan plan)
    {
        var value = (long)plan.NumberStart + (long)index * Math.Max(1, plan.NumberStep);
        var width = Math.Clamp(plan.NumberPad, 1, 18);
        return value.ToString($"D{width}", CultureInfo.InvariantCulture);
    }

    internal string Expand(FileEntry entry, int index, AdvancedRenamePlan plan, DateTimeOffset now)
    {
        var item = FileVariables.From(entry, now, index + 1);
        var (stem, ext) = entry.IsDir ? (entry.Name, "") : AdvancedRename.SplitFileName(entry.Name);
        var result = new StringBuilder();
        var invariant = CultureInfo.InvariantCulture;
        foreach (var part in _parts)
        {
            result.Append(part.Literal ? part.Text : part.Formula?.Format(item) ?? part.Text switch
            {
                "base" or "stem" => stem,
                "ext" => ext,
                "name" => item.Name,
                "parent" => PathRules.Basename(PathRules.GetParentPath(item.Path) ?? ""),
                "n" => Counter(index, plan),
                "yyyy" => now.ToString("yyyy", invariant),
                "mm" => now.ToString("MM", invariant),
                "dd" => now.ToString("dd", invariant),
                "hh" => now.ToString("HH", invariant),
                "min" => now.ToString("mm", invariant),
                "ss" => now.ToString("ss", invariant),
                "date" => now.ToString("yyyy-MM-dd", invariant),
                "time" => now.ToString("HHmmss", invariant),
                "rating" => (item.Annotation?.Rating ?? 0).ToString(invariant),
                "note" => item.Annotation?.Note ?? "",
                "bytes" => item.Bytes.ToString(invariant),
                "created" or "modified" => item.Date(part.Text)?.ToString("yyyy-MM-dd", invariant)
                    ?? throw new InvalidDataException($"The {part.Text} date is unavailable for {entry.Name}."),
                _ => throw new InvalidDataException("Unrecognized rename token.")
            });
            if (result.Length > 4096) throw new InvalidDataException("The expanded name is too long.");
        }
        return result.ToString();
    }
}
