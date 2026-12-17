namespace SimpleFile.Core;

/// <summary>
/// A set of paths compared as <see cref="PathRules.PathsEqual"/> compares two: without regard to case, to the
/// kind of separator or to one at the end. Each path is made comparable once, when it is added or asked for.
/// Use it where a list of paths is asked about many others; asked one by one with
/// <see cref="PathRules.PathsEqual"/>, both sides are made comparable again for every pair.
/// </summary>
public sealed class PathSet
{
    private readonly Dictionary<string, string> _written = new(StringComparer.Ordinal);

    public PathSet()
    {
    }

    public PathSet(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        foreach (var path in paths)
        {
            Add(path);
        }
    }

    public int Count => _written.Count;

    /// <summary>Adds <paramref name="path"/>; false when the set already holds a path equal to it.</summary>
    public bool Add(string path) => _written.TryAdd(PathRules.NormalizeComparablePath(path), path);

    public bool Contains(string path) => _written.ContainsKey(PathRules.NormalizeComparablePath(path));

    /// <summary>The path equal to <paramref name="path"/>, as it was written when it was first added.</summary>
    public bool TryGetWritten(string path, out string written) =>
        _written.TryGetValue(PathRules.NormalizeComparablePath(path), out written!);
}
