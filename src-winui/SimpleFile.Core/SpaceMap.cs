using System.Diagnostics;
using System.IO.Enumeration;

namespace SimpleFile.Core;

public enum SpaceKind { Folder, File, Group }

public sealed record SpaceItem(string Name, SpaceKind Kind, ulong Bytes, long Files, long Folders,
    long Skipped = 0, IReadOnlyList<SpaceItem>? Children = null)
{
    public string Size => EntryPresentation.FormatFileSize(Bytes);
    internal int Retained { get; init; } = 1;

    public string Description => Kind == SpaceKind.File ? $"{Bytes:N0} bytes" :
        $"{Files:N0} files  ·  {Folders:N0} folders" + (Skipped == 0 ? "" : $"  ·  {Skipped:N0} skipped");
}

public sealed record SpaceProgress(string Path, long Files, long Folders, ulong Bytes, long Skipped);
public sealed record SpaceSurvey(string Path, SpaceItem Root, IReadOnlyList<string> Warnings);

/// <summary>
/// Logical size by directory entry. Never opens file contents or follows reparse points.
/// Only the largest children need names in each directory. Totals include every observed
/// file even when we collapse its siblings or defer details to a second scan.
/// </summary>
public static class SpaceMap
{
    internal const int MaxChildren = 100;
    private const int MaxDepth = 512;
    private const int MaxRetained = 150_000;

    private readonly record struct Entry(string Name, FileAttributes Attributes, ulong Length);

    private sealed class Folder(string path) : IDisposable
    {
        private readonly PriorityQueue<SpaceItem, ulong> _top = new();
        private int _retained;
        private long _files, _folders, _otherCount;
        private ulong _bytes;
        private IEnumerator<Entry>? _items;
        public string Path => path;
        public long Skipped { get; set; }

        public bool Next(out Entry result)
        {
            if (_items is null)
            {
                SyncPaths.RequireDirectory(path);
                var options = new EnumerationOptions
                {
                    AttributesToSkip = 0,
                    IgnoreInaccessible = false,
                    BufferSize = 64 * 1024,
                };
                _items = new FileSystemEnumerable<Entry>(path,
                    (ref FileSystemEntry row) => new(row.FileName.ToString(), row.Attributes,
                        row.IsDirectory ? 0 : (ulong)Math.Max(0, row.Length)), options).GetEnumerator();
            }
            if (_items.MoveNext()) { result = _items.Current; return true; }
            result = default;
            return false;
        }

        public void File(Entry entry)
        {
            _bytes = checked(_bytes + entry.Length);
            _files++;
            if (_top.Count == MaxChildren && _top.Peek().Bytes > entry.Length) { _otherCount++; return; }
            Include(new(entry.Name, SpaceKind.File, entry.Length, 1, 0));
        }

        public void Directory(SpaceItem item)
        {
            _bytes = checked(_bytes + item.Bytes);
            _files += item.Files;
            _folders += item.Folders + 1;
            Skipped += item.Skipped;
            Include(item);
        }

        private void Include(SpaceItem item)
        {
            _top.Enqueue(item, item.Bytes);
            _retained += item.Retained;
            if (_top.Count > MaxChildren)
            {
                _retained -= _top.Dequeue().Retained;
                _otherCount++;
            }
            if (_retained <= MaxRetained) return;
            // Bound the tree for drives with hundreds of thousands of subfolders.
            // Summaries remain clickable, with a fresh scan on demand.
            var largest = _top.UnorderedItems.MaxBy(row => row.Element.Retained).Element;
            if (largest.Retained <= 1) return;
            _top.Remove(largest, out _, out _);
            _top.Enqueue(largest with { Children = null, Retained = 1 }, largest.Bytes);
            _retained -= largest.Retained - 1;
        }

        public SpaceItem Finish()
        {
            var children = _top.UnorderedItems.Select(it => it.Element).ToList();
            if (_otherCount != 0)
            {
                var (files, folders, bytes) = (_files, _folders, _bytes);
                foreach (var child in children)
                {
                    files -= child.Files;
                    folders -= child.Folders + (child.Kind == SpaceKind.Folder ? 1 : 0);
                    bytes -= child.Bytes;
                }
                children.Add(new($"{_otherCount:N0} smaller items", SpaceKind.Group, bytes, files, folders));
            }
            var name = System.IO.Path.GetFileName(path);
            return new(name.Length == 0 ? path : name, SpaceKind.Folder, _bytes, _files, _folders,
                Skipped, children.OrderByDescending(c => c.Bytes).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToArray())
                { Retained = 1 + _retained };
        }

        public void Dispose() => _items?.Dispose();
    }

    public static SpaceSurvey Scan(string directory, IProgress<SpaceProgress>? progress = null,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("Choose a folder or drive.");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var parents = new Stack<string>();
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent) parents.Push(dir.FullName);
        while (parents.TryPop(out var parent)) SyncPaths.RequireDirectory(parent);

        long files = 0, folders = 0, skipped = 0;
        ulong bytes = 0;
        List<string> warnings = [];
        var clock = Stopwatch.StartNew();
        var stack = new Stack<Folder>();
        stack.Push(new(root));
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var active = stack.Peek();
                if (progress != null && clock.ElapsedMilliseconds > 110)
                {
                    clock.Restart();
                    progress.Report(new(active.Path, files, folders, bytes, skipped));
                }
                Entry entry = default;
                var more = false;
                try { more = active.Next(out entry); }
                catch (Exception ex) when (stack.Count > 1 && ex is IOException or UnauthorizedAccessException)
                {
                    Skip(active, ex.Message);
                }
                if (!more)
                {
                    stack.Pop().Dispose();
                    var item = active.Finish();
                    if (stack.Count == 0)
                    {
                        progress?.Report(new(root, files, folders, bytes, skipped));
                        return new(root, item, warnings);
                    }
                    stack.Peek().Directory(item);
                }
                else if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    Skip(active, $"Link or reparse point skipped · {entry.Name}");
                }
                else if ((entry.Attributes & FileAttributes.Directory) != 0)
                {
                    if (stack.Count >= MaxDepth) { Skip(active, $"Depth limit reached · {entry.Name}"); continue; }
                    stack.Push(new(Path.Combine(active.Path, entry.Name)));
                    folders++;
                }
                else
                {
                    active.File(entry);
                    bytes = checked(bytes + entry.Length);
                    files++;
                }
            }
        }
        finally { foreach (var folder in stack) folder.Dispose(); }

        void Skip(Folder active, string reason)
        {
            active.Skipped++;
            skipped++;
            if (warnings.Count < 16) warnings.Add($"{active.Path} · {reason}");
        }
    }
}
