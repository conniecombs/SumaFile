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
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var twoFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in storedPaths)
        {
            if (!names.Add(path) && names.TryGetValue(path, out var first) && first != path)
                twoFiles.Add(path);
        }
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
