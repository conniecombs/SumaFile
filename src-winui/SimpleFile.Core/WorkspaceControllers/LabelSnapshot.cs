using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>Keep the previous map until every page of the new revision has arrived.</summary>
internal sealed class LabelSnapshot
{
    public List<Tag> Tags { get; } = [];
    public Dictionary<string, Tag[]> Assignments { get; } = new(StringComparer.OrdinalIgnoreCase);
    private readonly long _revision = -1;

    public LabelSnapshot() { }

    private LabelSnapshot(long revision, Dictionary<long, Tag> definitions, Dictionary<string, List<Tag>> links)
    {
        _revision = revision;
        Tags = [.. definitions.Values.OrderBy(tag => tag.Id)];
        Assignments = new(links.Count, LabelPathComparer.For(links.Keys));
        foreach (var (path, tags) in links)
            Assignments.Add(path, tags.Count == 1 ? [tags[0]] : tags.DistinctBy(t => t.Id).OrderBy(t => t.Id).ToArray());
    }

    internal async Task<LabelSnapshot> ReadAsync(FileOperationService ops, CancellationToken token)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var library = new Dictionary<long, Tag>();
            var links = new Dictionary<string, List<Tag>>(StringComparer.Ordinal);
            long cursor = 0, version = _revision;
            bool definitions = true;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var page = await ops.GetLabelPageAsync(cursor, version, definitions, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var first = definitions && cursor == 0;
                if (!first && version != page.Revision) break;
                if (first && page.Unchanged && page.Revision == _revision && _revision >= 0) return this;
                if (page.Unchanged || page.Revision < 0 || page.Next != 0 && page.Next <= cursor ||
                    page.Next != 0 && page.Tags.Length + page.Items.Length == 0 ||
                    (definitions ? page.Items.Length : page.Tags.Length) != 0)
                    throw new InvalidDataException("Invalid label page.");
                version = page.Revision;
                foreach (var tag in page.Tags)
                    if (tag.Id <= 0 || !library.TryAdd(tag.Id, tag))
                        throw new InvalidDataException("A label is missing its ID or appeared twice.");
                foreach (var item in page.Items)
                {
                    if (!library.TryGetValue(item.Id, out var tag) || string.IsNullOrWhiteSpace(item.Path))
                        throw new InvalidDataException("A label refers to an unknown definition or an empty path.");
                    if (!links.TryGetValue(item.Path, out var labels)) links[item.Path] = labels = [];
                    labels.Add(tag);
                }

                cursor = page.Next;
                if (cursor != 0) continue;
                if (!definitions) return new LabelSnapshot(version, library, links);
                definitions = false;
            }
        }
        throw new IOException("Labels are changing in another window. Refresh and try again.");
    }
}
