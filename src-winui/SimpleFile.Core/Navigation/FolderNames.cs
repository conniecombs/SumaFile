using System.IO.Enumeration;

namespace SimpleFile.Core;

/// <summary>Names for a single breadcrumb. Never probe grandchildren or open
/// individual directories. Keep memory bounded even for a huge flat folder.</summary>
internal sealed record FolderNames(string[] Names, bool Partial)
{
    internal const int DisplayLimit = 250;
    private const int MaxNames = 32_768;
    private const int MaxChars = 2_097_152;

    internal static Task<FolderNames> ReadAsync(string parent, string query, bool showHidden, bool natural,
        CancellationToken token) => PathProbe.Shared.RunAsync(parent, ct =>
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = false,
            AttributesToSkip = showHidden ? 0 : FileAttributes.Hidden | FileAttributes.System,
            RecurseSubdirectories = false,
        };
        var entries = new FileSystemEnumerable<string>(parent, (ref FileSystemEntry item) => item.FileName.ToString(), options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry item) =>
            {
                ct.ThrowIfCancellationRequested();
                return item.IsDirectory && item.FileName.Contains(query, StringComparison.OrdinalIgnoreCase);
            },
        };
        return Task.FromResult(Collect(entries, natural, ct));
    }, TimeSpan.FromSeconds(8), token);

    internal static FolderNames Collect(IEnumerable<string> entries, bool natural, CancellationToken token)
    {
        var names = new List<string>();
        int characters = 0;
        bool partial = false;
        foreach (var name in entries)
        {
            token.ThrowIfCancellationRequested();
            if (names.Count >= MaxNames || name.Length > MaxChars - characters)
            {
                partial = true;
                break;
            }
            characters += name.Length;
            names.Add(name);
        }
        var order = EntryPresentation.TextOrder(natural);
        names.Sort((left, right) =>
        {
            var value = order(left, right);
            return value != 0 ? value : string.CompareOrdinal(left, right);
        });
        token.ThrowIfCancellationRequested();
        return new(names.ToArray(), partial);
    }

    // For a large directory re-enumerate with the filter applied before the
    // memory bound, so that a folder beyond the first block stays reachable.
    internal (string[] Shown, int Count) Filter(string query)
    {
        var shown = new List<string>();
        int count = 0;
        foreach (var name in Names)
        {
            if (!name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            if (shown.Count < DisplayLimit) shown.Add(name);
            count++;
        }
        return (shown.ToArray(), count);
    }
}
