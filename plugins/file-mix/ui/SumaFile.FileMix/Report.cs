namespace SumaFile.FileMix;

internal static class Report
{
    public static string Describe(string? active, IReadOnlyList<string> selected, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var extensionTotals = new Dictionary<string, (int Count, long Bytes)>(StringComparer.OrdinalIgnoreCase);
        IEnumerable<FileInfo> items;
        if (selected.Count > 0) items = selected.Select(path => new FileInfo(path));
        else if (!string.IsNullOrWhiteSpace(active)) items = new DirectoryInfo(active).EnumerateFiles("*", SearchOption.TopDirectoryOnly);
        else throw new InvalidDataException("Open a folder or select files to summarize.");
        var skipped = 0;
        long bytes = 0;
        var files = 0;
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if ((item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) { skipped++; continue; }
                var ext = string.IsNullOrEmpty(item.Extension) ? "No extension" : item.Extension.ToLowerInvariant();
                var total = extensionTotals.GetValueOrDefault(ext);
                var size = item.Length;
                bytes += size;
                files++;
                extensionTotals[ext] = (total.Count + 1, total.Bytes + size);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
        }
        var heading = selected.Count == 0 ? "Top-level files" : "Selection";
        var lines = new List<string> { $"{heading}  ·  {files:N0} files  ·  {Size(bytes)}", "" };
        var groups = extensionTotals.OrderByDescending(pair => pair.Value.Bytes).ThenBy(pair => pair.Key, StringComparer.Ordinal).ToArray();
        foreach (var (ext, total) in groups.Take(8))
            lines.Add($"{ext}   ·   {total.Count:N0}   ·   {Size(total.Bytes)}");
        if (groups.Length > 8)
            lines.Add($"Other types   ·   {groups.Skip(8).Sum(g => g.Value.Count):N0}   ·   {Size(groups.Skip(8).Sum(g => g.Value.Bytes))}");
        if (skipped > 0) lines.Add($"\nSkipped {skipped:N0} folders, links or unavailable items.");
        return string.Join(Environment.NewLine, lines);
    }

    private static string Size(long value)
    {
        string[] units = ["bytes", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        var index = 0;
        var amount = (double)value;
        while (amount >= 1024 && index + 1 < units.Length) { index++; amount /= 1024; }
        return $"{amount:0.##} {units[index]}";
    }
}
