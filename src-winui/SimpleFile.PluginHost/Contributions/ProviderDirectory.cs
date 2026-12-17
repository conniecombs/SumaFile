using SimpleFile.Core;
using SimpleFile.PluginSdk;

namespace SimpleFile.PluginHost.Contributions;

public enum ProviderSort { Name, Size, Modified }
public enum ProviderVisit { Open, Back, Forward, Refresh }

public sealed record ProviderFileRow(PluginFileItem Entry)
{
    public string DisplayName => Entry.Name;
    public string Glyph => Entry.Directory ? "\uE8B7" : Entry.Link ? "\uE71B" : "\uE8A5";
    public string SizeText => Entry.Directory ? "" : EntryPresentation.FormatFileSize(Entry.Size);
    public string ModifiedText => DateTimeOffset.TryParse(Entry.Modified, out var date) ? date.LocalDateTime.ToString("g") : Entry.Modified;
    public string Details => $"{Entry.Path}\n{ModifiedText}  {SizeText}";
}

/// <summary>Case-sensitive provider navigation. Failed reads never consume the back stack.</summary>
public sealed class ProviderDirectory(IPluginFileSession session)
{
    private readonly Stack<string> _back = [];
    private readonly Stack<string> _forward = [];
    private PluginFolder? _current;

    public string Path => _current?.Path ?? session.StartPath;
    public string? Parent => _current?.Parent;
    public string? Back => _back.Count > 0 ? _back.Peek() : null;
    public string? Forward => _forward.Count > 0 ? _forward.Peek() : null;
    public int Total => _current?.Items.Count ?? 0;

    public async Task NavigateAsync(string path, ProviderVisit visit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var target = visit switch
        {
            ProviderVisit.Back => Back,
            ProviderVisit.Forward => Forward,
            ProviderVisit.Refresh => Path,
            _ => path,
        };
        if (target is null) return;
        if (!Absolute(target)) throw new ArgumentException("Use a server path starting with /.");
        var next = await session.ListAsync(target, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!Absolute(next.Path) || next.Parent is not null && !Absolute(next.Parent))
            throw new InvalidDataException("The provider returned an invalid path.");
        if (_current is not null)
        {
            switch (visit)
            {
                case ProviderVisit.Back:
                    _back.Pop();
                    _forward.Push(Path);
                    break;
                case ProviderVisit.Forward:
                    _forward.Pop();
                    _back.Push(Path);
                    break;
                case ProviderVisit.Open when next.Path != Path:
                    _back.Push(Path);
                    _forward.Clear();
                    break;
            }
        }
        _current = next;
    }

    public IReadOnlyList<ProviderFileRow> Visible(ProviderSort sort, bool descending, string filter,
        bool showHidden, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (_current is not { } folder) return [];
        var query = folder.Items.Where(item => (showHidden || !item.Hidden)
            && item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).OrderByDescending(item => item.Directory);
        var sorted = sort switch
        {
            ProviderSort.Size => descending ? query.ThenByDescending(e => e.Size) : query.ThenBy(e => e.Size),
            ProviderSort.Modified => descending ? query.ThenByDescending(e => e.Modified, StringComparer.Ordinal)
                : query.ThenBy(e => e.Modified, StringComparer.Ordinal),
            _ => descending ? query.ThenByDescending(e => e.Name, StringComparer.OrdinalIgnoreCase)
                : query.ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
        };
        return sorted.ThenBy(e => e.Name, StringComparer.Ordinal).Select(item =>
        {
            token.ThrowIfCancellationRequested();
            return new ProviderFileRow(item);
        }).ToArray();
    }

    private static bool Absolute(string path) => !string.IsNullOrEmpty(path) && path[0] == '/' && !path.Any(char.IsControl);

    public static bool SingleName(string name) => !string.IsNullOrWhiteSpace(name)
        && name is not "." and not ".." && !name.Contains('/') && !name.Any(char.IsControl);
}
