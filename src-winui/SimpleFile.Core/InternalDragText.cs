namespace SimpleFile.Core;

/// <summary>
/// The text SumaFile puts on a drag of its own rows, for a drop that gets no file items: a marker, a bar, and
/// the paths, one to a line. Written and read here, so that the two cannot drift apart.
/// </summary>
public static class InternalDragText
{
    public const string Format = "simplefile-internal";

    public static string Write(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return $"{Format}|{string.Join('\n', paths)}";
    }

    /// <summary>
    /// The paths of <paramref name="text"/>; none when it is not SumaFile's own. The first path shares its line
    /// with the marker: read by lines with the first line dropped, a drag of one row gave nothing and a drag of
    /// several lost its first.
    /// </summary>
    public static IReadOnlyList<string> Read(string? text)
    {
        var marker = Format + "|";
        if (text is null || !text.StartsWith(marker, StringComparison.Ordinal))
        {
            return [];
        }

        return [.. text[marker.Length..].Split('\n').Select(path => path.TrimEnd('\r')).Where(path => path.Length > 0)];
    }
}
