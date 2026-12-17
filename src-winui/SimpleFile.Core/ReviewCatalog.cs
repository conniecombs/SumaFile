using System.Text.Json;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>A local catalogue of saved paths. No directory enumeration, existence check or thumbnail read.</summary>
internal sealed record ReviewItem(string Path, int Rating, string Note, Tag[] Tags)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string Stars => AnnotationIndex.Stars(Rating);
    public string Labels => EntryPresentation.LabelsText(Tags);
    public string Summary => Note.Length == 0 ? Labels : AnnotationIndex.SingleLine(Note);
}

internal sealed class ReviewCatalog
{
    private readonly ReviewItem[] _all;
    public int Count => _all.Length;

    public ReviewCatalog(AnnotationIndex notes, IReadOnlyDictionary<string, Tag[]> labels, CancellationToken token)
    {
        var all = new List<ReviewItem>(Math.Max(notes.Count, labels.Count));
        foreach (var item in notes.Items)
        {
            token.ThrowIfCancellationRequested();
            all.Add(new(item.Path, item.Rating, item.Note, labels.GetValueOrDefault(item.Path) ?? []));
        }
        foreach (var (path, tags) in labels)
        {
            token.ThrowIfCancellationRequested();
            if (tags.Length > 0 && notes.Find(path) == null) all.Add(new(path, 0, "", tags));
        }
        // Rank once. Subsequent filters keep a stable order even for case-sensitive folders.
        _all = all.OrderByDescending(item => item.Rating)
            .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Path, StringComparer.Ordinal).ToArray();
        token.ThrowIfCancellationRequested();
    }

    public ReviewItem[] Find(string query, int minimum, long? label, bool notesOnly, CancellationToken token)
    {
        var term = query.Trim();
        if (minimum == 0 && term.Length == 0 && label == null && !notesOnly) return _all;
        var result = new List<ReviewItem>();
        const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
        foreach (var item in _all)
        {
            token.ThrowIfCancellationRequested();
            if (item.Rating < minimum || notesOnly && item.Note.Length == 0) continue;
            if (label.HasValue && !Array.Exists(item.Tags, tag => tag.Id == label.Value)) continue;
            if (term.Length == 0 || item.Note.Contains(term, comparison) || item.Path.Contains(term, comparison)
                || Array.Exists(item.Tags, tag => tag.Name.Contains(term, comparison))) result.Add(item);
        }
        return [.. result];
    }

    public static Task<string> ExportAsync(string folder, IReadOnlyList<ReviewItem> matches, CancellationToken token) =>
        Task.Run(() => NewReport.Write(folder, "SumaFile ratings and labels", ".json", stream =>
        {
            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            json.WriteStartObject();
            json.WriteString("format", "sumafile.reviews.v1");
            json.WriteString("exportedUtc", DateTime.UtcNow);
            json.WriteStartArray("items");
            foreach (var item in matches)
            {
                token.ThrowIfCancellationRequested();
                json.WriteStartObject();
                json.WriteString("path", item.Path);
                json.WriteNumber("rating", item.Rating);
                json.WriteString("note", item.Note);
                json.WriteStartArray("labels");
                foreach (var tag in item.Tags)
                {
                    json.WriteStartObject();
                    json.WriteString("name", tag.Name);
                    json.WriteString("color", tag.Color);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
                json.WriteEndObject();
                if (json.BytesPending > 128 * 1024) json.Flush();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }, token), token);
}
