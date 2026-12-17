using SimpleFile.Ipc;

namespace SimpleFile.Core;

public interface IAnnotationBackend
{
    Task<AnnotationPage> GetFileAnnotationsAsync(long after, long known, CancellationToken ct = default);
    Task<long> SetFileAnnotationsAsync(AnnotationChange[] changes, CancellationToken ct = default);
}

/// <summary>A consistent read-only snapshot. No file-system lookups are needed to draw or sort a row.</summary>
public sealed class AnnotationIndex
{
    public static readonly AnnotationIndex Empty = new(-1, []);
    public const int MaxNoteLength = 2048;
    public long Revision { get; }
    private readonly Dictionary<string, FileAnnotation> _byPath;
    public IReadOnlyCollection<FileAnnotation> Items => _byPath.Values;
    public int Count => _byPath.Count;

    internal AnnotationIndex(long revision, IReadOnlyList<FileAnnotation> items)
    {
        Revision = revision;
        var comparer = LabelPathComparer.For(items.Select(x => x.Path));
        _byPath = new(items.Count, comparer);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Path) || item.Rating is < 0 or > 5 ||
                item.Note is null || item.Note.Length > MaxNoteLength ||
                (item.Rating == 0 && item.Note.Length == 0) || !_byPath.TryAdd(item.Path, item))
                throw new InvalidDataException("Received an invalid or duplicate file annotation.");
        }
    }

    public FileAnnotation? Find(string path) => Count == 0 ? null : _byPath.GetValueOrDefault(path);

    private static readonly string[] Ratings = ["", "★", "★★", "★★★", "★★★★", "★★★★★"];
    public static string Stars(int rating) => rating is > 0 and <= 5 ? Ratings[rating] : "";

    public static string SingleLine(string? note) => note?.ReplaceLineEndings(" ").Replace('\t', ' ') ?? "";

    public FileAnnotation[] Search(string text, int minimum, bool notesOnly, CancellationToken token = default)
    {
        var query = text.Trim();
        return Items.Where(item =>
        {
            token.ThrowIfCancellationRequested();
            return item.Rating >= minimum && (!notesOnly || item.Note.Length > 0)
                && (query.Length == 0 || item.Note.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || item.Path.Contains(query, StringComparison.OrdinalIgnoreCase));
        }).OrderByDescending(item => item.Rating).ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Path, StringComparer.Ordinal).ToArray();
    }

    /// <summary>Null keeps a value, zero removes a rating, and an empty string clears the note.</summary>
    public AnnotationChange[] Plan(IEnumerable<string> paths, int? rating, string? note)
    {
        if (rating is < 0 or > 5) throw new ArgumentOutOfRangeException(nameof(rating));
        if (note is { Length: > MaxNoteLength } || note?.Contains('\0') == true)
            throw new ArgumentException("Enter a note of up to 2,048 characters.", nameof(note));
        var byEdit = new Dictionary<(int OldRating, string OldNote, int Rating, string Note), List<string>>();
        // Case-distinct entries in a single selection are separate files even
        // on their very first edit, before either spelling has been stored.
        var input = paths as IReadOnlyCollection<string> ?? paths.ToArray();
        var spellings = LabelPathComparer.For(input);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in input)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\0')) throw new ArgumentException("Invalid file path.", nameof(paths));
            if (!names.Add(path)) continue;
            var before = Find(path);
            if (before != null && !spellings.Equals(before.Path, path)) before = null;
            var oldRating = before?.Rating ?? 0;
            var oldNote = before?.Note ?? "";
            var nextRating = rating ?? oldRating;
            var nextNote = note ?? oldNote;
            if (oldRating == nextRating && oldNote == nextNote) continue;
            var key = (oldRating, oldNote, nextRating, nextNote);
            if (!byEdit.TryGetValue(key, out var list)) byEdit[key] = list = [];
            list.Add(before?.Path ?? path);
        }
        return byEdit.Select(e => new AnnotationChange
        {
            BeforeRating = e.Key.OldRating, BeforeNote = e.Key.OldNote,
            Rating = e.Key.Rating, Note = e.Key.Note, Paths = [.. e.Value],
        }).ToArray();
    }

    internal async Task<AnnotationIndex> ReadAsync(IAnnotationBackend backend, CancellationToken token)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long cursor = 0, version = Revision;
            var items = new List<FileAnnotation>();
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var page = await backend.GetFileAnnotationsAsync(cursor, version, token).ConfigureAwait(false);
                if (cursor == 0 && page.Unchanged && page.Revision == Revision) return this;
                if (cursor > 0 && page.Revision != version) break;
                if (page.Unchanged || page.Revision < 0 || page.Next != 0 && (page.Next <= cursor || page.Items.Length == 0))
                    throw new InvalidDataException("Invalid ratings and notes page.");
                version = page.Revision;
                items.AddRange(page.Items);
                if (page.Next == 0) return new AnnotationIndex(version, items);
                cursor = page.Next;
            }
        }
        throw new IOException("Ratings and notes are changing in another window. Refresh and try again.");
    }
}

public sealed class FileAnnotations
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile AnnotationIndex _index = AnnotationIndex.Empty;
    public AnnotationIndex Index => _index;
    internal event Action? Changed;
    public string? ReadError { get; private set; }

    public async Task RefreshAsync(IAnnotationBackend backend, CancellationToken token = default)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        bool changed = false;
        try
        {
            var previous = _index;
            var next = await previous.ReadAsync(backend, token).ConfigureAwait(false);
            changed = !ReferenceEquals(previous, next) && (previous.Count > 0 || next.Count > 0);
            _index = next;
            ReadError = null;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Keep the last complete snapshot. Never let a metadata error prevent folder browsing.
            ReadError = error.Message;
        }
        finally { _gate.Release(); }
        if (changed) Changed?.Invoke();
    }

    public async Task ApplyAsync(IAnnotationBackend backend, AnnotationChange[] changes, UndoStack undo, CancellationToken token = default)
    {
        if (changes.Length == 0) return;
        var saved = changes.Select(change => change with { Paths = [.. change.Paths] }).ToArray();
        var reverse = saved.Select(edit => edit with
        {
            BeforeRating = edit.Rating, BeforeNote = edit.Note, Rating = edit.BeforeRating, Note = edit.BeforeNote,
        }).ToArray();
        int count = saved.Sum(group => group.Paths.Length);
        await WriteAsync(saved, true, token).ConfigureAwait(false);

        async Task WriteAsync(AnnotationChange[] batch, bool record, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            // Once dispatched this is one transaction. Wait for its actual outcome.
            await backend.SetFileAnnotationsAsync(batch, CancellationToken.None).ConfigureAwait(false);
            if (record)
            {
                undo.Push(new UndoEntry
                {
                    Description = count == 1 ? "Edit rating and note" : $"Edit ratings and notes on {count:N0} items",
                    Undo = next => WriteAsync(reverse, false, next),
                    Redo = next => WriteAsync(saved, false, next),
                });
            }
            await RefreshAsync(backend, CancellationToken.None).ConfigureAwait(false);
        }
    }
}

public sealed partial class ExplorerWorkspace
{
    public FileAnnotations Annotations { get; } = new();

    private void AnnotationsChanged()
    {
        lock (Gate)
        {
            Primary.BumpContentVersion();
            Secondary.BumpContentVersion();
        }
        NotifyChanged();
    }
}
