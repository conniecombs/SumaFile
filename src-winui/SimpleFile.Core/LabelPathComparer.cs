namespace SimpleFile.Core;

/// <summary>
/// Compares the paths of the label map. A path is one file however its case is written, as on a Windows
/// drive, unless the label store holds two spellings of it: those are two files in a case-sensitive
/// folder, and they are told apart to the character.
/// </summary>
public sealed class LabelPathComparer : IEqualityComparer<string>
{
    private readonly HashSet<string> _twoFiles;

    private LabelPathComparer(HashSet<string> twoFiles) => _twoFiles = twoFiles;

    /// <summary>The comparer for a map that holds exactly <paramref name="storedPaths"/>.</summary>
    public static LabelPathComparer For(IEnumerable<string> storedPaths)
    {
        ArgumentNullException.ThrowIfNull(storedPaths);
        var twoFiles = storedPaths
            .GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Distinct(StringComparer.Ordinal).Skip(1).Any())
            .Select(group => group.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new LabelPathComparer(twoFiles);
    }

    public bool Equals(string? x, string? y)
    {
        if (x is null || y is null) return x is null && y is null;
        return _twoFiles.Contains(x)
            ? string.Equals(x, y, StringComparison.Ordinal)
            : string.Equals(x, y, StringComparison.OrdinalIgnoreCase);
    }

    // Two spellings of one path share a hash either way, so both rules above agree with it.
    public int GetHashCode(string obj) => StringComparer.OrdinalIgnoreCase.GetHashCode(obj);
}
