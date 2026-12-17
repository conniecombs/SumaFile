using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>The row list and selection in the two-file comparison. No file access or editing.</summary>
public sealed record ComparisonLine(int Index, string Kind, string LeftNumber, string RightNumber,
    string Left, string Right)
{
    public string Marker => Kind switch { "added" => "+", "removed" => "−", "modified" => "≠", _ => "" };
    public bool Changed => Kind != "equal";
    public string LeftPreview => Abbreviate(Left);
    public string RightPreview => Abbreviate(Right);
    public string Description => $"{Kind} {LeftNumber} {LeftPreview}   {RightNumber} {RightPreview}";

    // Keep the virtual list cheap even if the entire document is one line.
    // Selecting the row exposes the complete line on each side.
    private static string Abbreviate(string value)
    {
        if (value.Length <= 512) return value;
        return value[..(char.IsHighSurrogate(value[511]) ? 511 : 512)] + "…";
    }
}

public sealed class ComparisonDocument
{
    public string Summary { get; }
    public bool IsBinary { get; }
    public IReadOnlyList<ComparisonLine> Lines { get; }
    public ComparisonDocument(FileComparison data)
    {
        IsBinary = data.ComparisonType == "binary";
        if (!IsBinary)
        {
            Summary = FileComparisonText.TextSummary(data);
            Lines = data.Rows.Select((row, index) => new ComparisonLine(index, row.Kind,
                row.LeftLine?.ToString() ?? "", row.RightLine?.ToString() ?? "",
                row.LeftText ?? "", row.RightText ?? "")).ToArray();
            return;
        }

        Summary = data.Identical ? $"Identical · {data.LeftSize:N0} bytes"
            : (data.DifferentBytes is { } n ? $"{n:N0} differing bytes" : "Files differ")
            + (data.FirstDifference is { } offset ? $" · first at 0x{offset:X}" : "")
            + (data.BinaryRowsTruncated ? $" · showing the first {data.BinaryRows.Count:N0} differing rows" : "");
        Lines = data.BinaryRows.Select((row, index) => new ComparisonLine(index, row.Different ? "modified" : "equal",
            $"{row.Offset:X}", $"{row.Offset:X}", $"{row.LeftHex}   {row.LeftAscii}", $"{row.RightHex}   {row.RightAscii}")).ToArray();
    }

    public IReadOnlyList<ComparisonLine> Filter(string search, bool changesOnly)
    {
        if (search.Length == 0 && !changesOnly) return Lines;
        return Lines.Where(line => (!changesOnly || line.Changed) &&
            (search.Length == 0 || line.Left.Contains(search, StringComparison.OrdinalIgnoreCase)
                || line.Right.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    public static int FindChange(IReadOnlyList<ComparisonLine> rows, int index, int direction)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        if (index < 0 || index >= rows.Count) index = direction > 0 ? -1 : 0;
        for (var n = 0; n < rows.Count; n++)
        {
            index = (index + direction + rows.Count) % rows.Count;
            if (rows[index].Changed) return index;
        }
        return -1;
    }
}
