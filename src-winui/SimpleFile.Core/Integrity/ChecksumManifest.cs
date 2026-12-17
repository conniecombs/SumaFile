using System.Diagnostics;
using System.Text.Json;

namespace SimpleFile.Core;

public enum ChecksumStatus { Hashed, Matched, Changed, Missing, Unlisted, Blocked, Unreadable }

public sealed record ChecksumItem(string Name, ChecksumStatus Status, long Size = 0, string? Actual = null,
    string? Expected = null, string? Reason = null)
{
    public bool Problem => Status is not (ChecksumStatus.Hashed or ChecksumStatus.Matched);
    public string Label => Status.ToString();
    public string SizeText => Actual is null ? "—" : EntryPresentation.FormatFileSize((ulong)Size);
    public string Display => ArchiveReview.DisplayName(Name);
    public string Detail => Reason ?? Actual ?? "";
}

public sealed record ChecksumProgress(string Phase, string Name, int Completed, int Total, long Bytes);

public sealed record ChecksumResult(string Manifest, ChecksumAlgorithm Algorithm, bool Creating, IReadOnlyList<ChecksumItem> Items)
{
    public int Problems { get; } = Items.Count(item => item.Problem);
    public bool Success => Problems == 0 && Items.Count != 0;
    public string Summary => Creating
        ? Success ? $"Saved {Items.Count:N0} checksums" : $"{Problems:N0} problems. No manifest was saved."
        : Success ? $"All {Items.Count:N0} checksums match" : $"{Items.Count - Problems:N0} matched  ·  {Problems:N0} with problems";

    public Task<string> ExportAsync(string directory, CancellationToken token = default) =>
        Task.Run(() => NewReport.Write(directory, "Checksum report", ".json", stream =>
        {
            using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            writer.WriteStartObject();
            writer.WriteString("format", "sumafile.checksums.v1");
            writer.WriteString("manifest", Manifest);
            writer.WriteString("algorithm", Algorithm.AlgorithmName().Name);
            writer.WriteString("operation", Creating ? "create" : "verify");
            writer.WriteBoolean("success", Success);
            writer.WriteNumber("problems", Problems);
            writer.WriteStartArray("results");
            foreach (var item in Items)
            {
                token.ThrowIfCancellationRequested();
                writer.WriteStartObject();
                writer.WriteString("name", item.Name);
                writer.WriteString("status", item.Label);
                writer.WriteNumber("bytes", item.Size);
                if (item.Actual is not null) writer.WriteString("actual", item.Actual);
                if (item.Expected is not null) writer.WriteString("expected", item.Expected);
                if (item.Reason is not null) writer.WriteString("detail", item.Reason);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
        }, token), token);
}

/// <summary>One read-only scan rooted in the chosen folder. A creation publishes
/// a new manifest only after every input has been read and checked.</summary>
public sealed class ChecksumManifest
{
    private readonly string _root;
    private readonly string _resolvedRoot;
    private readonly string _rootId;
    private readonly ChecksumAlgorithm _algorithm;
    private readonly CancellationToken _token;
    private readonly IProgress<ChecksumProgress>? _progress;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _nextUpdate;
    private long _bytes;
    private string? _phase;

    private ChecksumManifest(string folder, ChecksumAlgorithm algorithm, IProgress<ChecksumProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\?\", StringComparison.Ordinal)
            || folder.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("Choose an ordinary file system folder.");
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        _resolvedRoot = SyncPaths.VerifyRoot(_root);
        _rootId = SyncPaths.RootIdentity(_root);
        _progress = progress;
        _token = token;
        _algorithm = algorithm;
    }

    public static Task<ChecksumResult> CreateAsync(string folder, IReadOnlyList<string> paths, string fileName,
        ChecksumAlgorithm algorithm = ChecksumAlgorithm.Sha256, IProgress<ChecksumProgress>? progress = null,
        CancellationToken token = default)
    {
        var inputs = paths.ToArray();
        return Task.Run(() => new ChecksumManifest(folder, algorithm, progress, token).Create(inputs, fileName), token);
    }

    public static Task<ChecksumResult> VerifyAsync(string manifest, bool includeUnlisted = false,
        IProgress<ChecksumProgress>? progress = null, CancellationToken token = default) =>
        Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var parent = Path.GetDirectoryName(manifest);
            if (!ChecksumFormat.IsManifest(manifest) || string.IsNullOrWhiteSpace(parent))
                throw new InvalidDataException("Choose a .sha256 or .sha512 file.");
            var algorithm = manifest.EndsWith(".sha512", StringComparison.OrdinalIgnoreCase)
                ? ChecksumAlgorithm.Sha512 : ChecksumAlgorithm.Sha256;
            var session = new ChecksumManifest(parent, algorithm, progress, token);
            return session.Verify(Path.GetFullPath(manifest), includeUnlisted);
        }, token);

    private ChecksumResult Create(string[] paths, string fileName)
    {
        var output = Path.Combine(_root, ChecksumFormat.OutputName(fileName, _algorithm));
        if (File.Exists(output) || Directory.Exists(output)) throw new IOException("That name is taken. Choose a new checksum file name.");
        var issues = new List<ChecksumItem>();
        var inputs = Discover(paths, issues);
        if (inputs.Count == 0 && issues.Count == 0) throw new InvalidDataException("Select one or more regular files or nonempty folders.");
        var items = new List<ChecksumItem>(inputs.Count + issues.Count);
        var stamps = new List<string?>(inputs.Count);
        foreach (var name in inputs.Order(StringComparer.OrdinalIgnoreCase))
        {
            var item = Hash(name, null, items.Count, inputs.Count, out var stamp);
            items.Add(item);
            stamps.Add(stamp);
        }
        items.AddRange(issues);
        _token.ThrowIfCancellationRequested();
        if (!items.Any(item => item.Problem))
        {
            CheckRoot();
            // A small file near the start of a large set may have changed
            // while later files were being read. Recheck just before publishing.
            for (int i = 0; i < items.Count; i++)
            {
                _token.ThrowIfCancellationRequested();
                var row = items[i];
                Update("Checking inputs", row.Name, i, items.Count);
                if (stamps[i] != FileRevision.Read(Resolve(row.Name)))
                    items[i] = row with { Status = ChecksumStatus.Changed, Reason = "Changed while the manifest was being prepared." };
            }
            if (!items.Any(item => item.Problem))
            {
                CheckRoot();
                NewReport.WriteAt(output, stream =>
                {
                    using var writer = new StreamWriter(stream, ChecksumFormat.Utf8, 64 * 1024, leaveOpen: true) { NewLine = "\n" };
                    long written = 0;
                    foreach (var row in items)
                    {
                        _token.ThrowIfCancellationRequested();
                        var line = $"{row.Actual!.ToLowerInvariant()}  {row.Name}";
                        written += ChecksumFormat.Utf8.GetByteCount(line) + 1;
                        if (written > ChecksumFormat.MaxBytes) throw new InvalidDataException("The manifest would exceed 64 MiB.");
                        writer.WriteLine(line);
                    }
                    writer.Flush();
                    CheckRoot();
                }, _token);
            }
        }
        Update("Finished", "", items.Count, items.Count, force: true);
        return new(output, _algorithm, true, items);
    }

    private ChecksumResult Verify(string manifest, bool extras)
    {
        Update("Reading checksums", Path.GetFileName(manifest), 0, 0);
        using var stream = Open(manifest);
        var listed = ChecksumFormat.Parse(stream, _algorithm, _token);
        var items = new List<ChecksumItem>(listed.Count);
        foreach (var entry in listed)
        {
            var path = Resolve(entry.Name);
            if (PathRules.PathsEqual(path, manifest)) throw new InvalidDataException("A checksum file cannot list itself.");
        }
        foreach (var entry in listed)
        {
            _token.ThrowIfCancellationRequested();
            items.Add(Hash(entry.Name, entry.Digest, items.Count, listed.Count, out _));
        }
        if (extras)
        {
            var known = listed.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            known.Add(Path.GetFileName(manifest));
            var issues = new List<ChecksumItem>();
            var all = Discover([_root], issues);
            foreach (var name in all.Order(StringComparer.OrdinalIgnoreCase))
                if (!known.Contains(name)) items.Add(new(name, ChecksumStatus.Unlisted, Reason: "Not listed in this manifest."));
            items.AddRange(issues.Where(item => !known.Contains(item.Name)));
        }
        CheckRoot();
        Update("Finished", "", items.Count, items.Count, force: true);
        return new(manifest, _algorithm, false, items);
    }

    private List<string> Discover(string[] inputs, List<ChecksumItem> issues)
    {
        var visited = new HashSet<string>(PathRules.PathComparer);
        var files = new List<string>();
        var pending = new Stack<string>();
        foreach (var input in inputs)
        {
            if (!Path.IsPathFullyQualified(input)) throw new InvalidDataException("Choose files in the active folder.");
            var path = Path.GetFullPath(input);
            if (!SyncPaths.Under(path, _root)) throw new InvalidDataException("Every selection must be inside the manifest folder.");
            pending.Push(path);
        }
        while (pending.TryPop(out var path))
        {
            _token.ThrowIfCancellationRequested();
            if (!visited.Add(path)) continue;
            var isRoot = PathRules.PathsEqual(path, _root);
            var name = isRoot ? "." : ChecksumFormat.Relative(Path.GetRelativePath(_root, path));
            Update("Counting files", name, files.Count, 0);
            try
            {
                if (!isRoot && !SyncPaths.CheckParents(_root, path)) throw new DirectoryNotFoundException();
                var attrs = File.GetAttributes(path);
                if (IsBlocked(attrs)) issues.Add(new(name, ChecksumStatus.Blocked, Reason: Blocked));
                else if ((attrs & FileAttributes.Directory) == 0) files.Add(name);
                else
                {
                    foreach (var child in Directory.EnumerateFileSystemEntries(path))
                    {
                        _token.ThrowIfCancellationRequested();
                        if (pending.Count + files.Count + issues.Count >= ChecksumFormat.MaxEntries)
                            throw new InvalidDataException($"Choose a smaller set of up to {ChecksumFormat.MaxEntries:N0} files.");
                        pending.Push(child);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                issues.Add(new(name, SyncPaths.Missing(error) ? ChecksumStatus.Missing : ChecksumStatus.Unreadable, Reason: error.Message));
            }
            if (files.Count + issues.Count > ChecksumFormat.MaxEntries)
                throw new InvalidDataException($"Choose a smaller set of up to {ChecksumFormat.MaxEntries:N0} files.");
        }
        return files;
    }

    private const string Blocked = "Links, junctions and online-only files are excluded. Use an ordinary local copy.";

    private static bool IsBlocked(FileAttributes a) =>
        (a & (FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)0x00400000)) != 0;

    private string Resolve(string name) => SyncPaths.Resolve(_root, name.Replace('/', '\\'), versions: true);

    private FileStream Open(string path)
    {
        _token.ThrowIfCancellationRequested();
        if (!SyncPaths.CheckParents(_root, path)) throw new DirectoryNotFoundException("Parent folder missing.");
        var attrs = File.GetAttributes(path);
        if (IsBlocked(attrs) || (attrs & FileAttributes.Directory) != 0)
            throw new InvalidDataException((attrs & FileAttributes.Directory) != 0 ? "Expected a file." : Blocked);
        var file = FileRevision.OpenOrdinaryFile(path);
        try
        {
            if (SyncPaths.ResolvedPath(file.SafeFileHandle) is not { } resolved || !SyncPaths.Under(resolved, _resolvedRoot))
                throw new InvalidDataException("The opened file could not be confirmed inside the manifest folder.");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private ChecksumItem Hash(string name, string? expected, int completed, int total, out string? stamp)
    {
        stamp = null;
        _token.ThrowIfCancellationRequested();
        try
        {
            var path = Resolve(name);
            using var stream = Open(path);
            var before = FileRevision.Read(path);
            if (before.Length == 0) throw new IOException("Could not identify the input file.");
            var bytes = stream.Length;
            Update("Hashing", name, completed, total);
            var hash = FileDigest.Read(stream, _token, n => Update("Hashing", name, completed, total, n), _algorithm.AlgorithmName());
            FileRevision.Require(path, before);
            stamp = before;
            _bytes += bytes;
            var status = expected is null ? ChecksumStatus.Hashed : expected == hash ? ChecksumStatus.Matched : ChecksumStatus.Changed;
            return new(name, status, bytes, hash, expected);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            var status = SyncPaths.Missing(e) ? ChecksumStatus.Missing :
                e is InvalidDataException ? ChecksumStatus.Blocked : ChecksumStatus.Unreadable;
            return new(name, status, Expected: expected, Reason: e.Message);
        }
    }

    private void CheckRoot()
    {
        _token.ThrowIfCancellationRequested();
        if (!PathRules.PathsEqual(SyncPaths.VerifyRoot(_root), _resolvedRoot) || _rootId != SyncPaths.RootIdentity(_root))
            throw new IOException("The manifest folder changed during this operation.");
    }

    private void Update(string phase, string name, int count, int total, long partial = 0, bool force = false)
    {
        if (_progress is null || !force && _phase == phase && _clock.ElapsedMilliseconds < _nextUpdate) return;
        _phase = phase;
        _nextUpdate = _clock.ElapsedMilliseconds + 100;
        _progress.Report(new(phase, name, count, total, _bytes + partial));
    }
}
