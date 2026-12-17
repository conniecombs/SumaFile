using System.Diagnostics;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Optional read-only evidence for a held job. Compare only the requested names.
/// Results never authorize adopting, replacing or deleting a file.
/// </summary>
internal sealed class TransferHoldCheck(CancellationToken token, IProgress<string>? progress = null)
{
    private const int ExampleLimit = 12;
    private const int DepthLimit = 128;
    private const FileAttributes Recall = (FileAttributes)(0x00040000 | 0x00400000);
    private const FileAttributes Excluded = FileAttributes.Offline | FileAttributes.ReparsePoint |
        FileAttributes.Device | Recall;
    private readonly Stopwatch _update = Stopwatch.StartNew();
    private readonly List<string> _examples = [];
    private int _consecutiveErrors;
    private bool _stopped;
    internal long Matching { get; private set; }
    internal long Different { get; private set; }
    internal long Missing { get; private set; }
    internal long Unreadable { get; private set; }
    internal long Manual { get; private set; }
    internal IReadOnlyList<string> Examples => _examples;

    internal string Counts => $"{Matching:N0} matching · {Different:N0} different · {Missing:N0} missing at destination" +
        $" · {Unreadable:N0} unreadable · {Manual:N0} need manual review";
    internal string Summary => (_stopped ? "Stopped after read failures. Counts are partial. " : "") + Counts;

    // Bound memory by the depth of the current folder and the number of
    // examples, independent of how many files are in a directory.
    internal void Compare(IEnumerable<TransferItemRequest> items)
    {
        token.ThrowIfCancellationRequested();
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var source = SyncPaths.Root(item.Source);
                var destination = SyncPaths.Root(item.Destination);
                if (PathRules.PathsEqual(source, destination) ||
                    Path.GetDirectoryName(source) is not { } left || Path.GetDirectoryName(destination) is not { } right)
                {
                    Skip(source);
                    continue;
                }
                CompareEntry(source, destination, CheckedRoot(left), CheckedRoot(right), 0);
            }
            catch (InvalidDataException) { Skip(item.Source); }
            catch (Exception error) when (ReadFailed(error)) { Unavailable(item.Source); }
            if (_stopped) break;
        }
        token.ThrowIfCancellationRequested();
    }

    private string CheckedRoot(string path)
    {
        // Check ancestors from the volume down. Do not even enumerate a
        // selected directory through an online-only parent or junction.
        var root = Path.GetPathRoot(path) ?? throw new InvalidDataException();
        var current = root;
        CheckDirectory(current);
        foreach (var part in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            CheckDirectory(current);
        }
        return OperatingSystem.IsWindows() ? SyncPaths.VerifyRoot(path) : path;
    }

    private void CheckDirectory(string path)
    {
        token.ThrowIfCancellationRequested();
        if ((File.GetAttributes(path) & (Excluded | FileAttributes.Directory)) != FileAttributes.Directory)
            throw new InvalidDataException();
    }

    private void CompareEntry(string source, string destination, string left, string right, int depth)
    {
        token.ThrowIfCancellationRequested();
        Report();
        try
        {
            var name = Path.GetFileName(source);
            if (depth >= DepthLimit || !SyncPaths.ValidPart(name) || SyncPaths.Leftover(name)
                || SyncPaths.Leftover(Path.GetFileName(destination)))
            {
                Skip(source);
                return;
            }
            FileAttributes before;
            try { before = File.GetAttributes(source); }
            catch (FileNotFoundException) { Skip(source); return; }
            if ((before & Excluded) != 0) { Skip(source); return; }
            FileAttributes after;
            try { after = File.GetAttributes(destination); }
            catch (FileNotFoundException)
            {
                // Only claim missing when its parent is reachable. A missing
                // folder counts once. Do not enumerate its entire subtree.
                CheckDirectory(Path.GetDirectoryName(destination)!);
                Missing++;
                Note("Missing", destination);
                return;
            }
            if ((after & Excluded) != 0) { Skip(destination); return; }
            if (((before ^ after) & FileAttributes.Directory) != 0)
            {
                Different++;
                Note("Different types", destination);
                return;
            }
            if ((before & FileAttributes.Directory) != 0)
            {
                foreach (var child in Directory.EnumerateFileSystemEntries(source))
                {
                    CompareEntry(child, Path.Combine(destination, Path.GetFileName(child)), left, right, depth + 1);
                    if (_stopped) break;
                }
                return;
            }
            using var original = FileRevision.OpenOrdinaryFile(source);
            using var copy = FileRevision.OpenOrdinaryFile(destination);
            var first = Identity(original, left);
            var second = Identity(copy, right);
            var same = original.Length == copy.Length &&
                FileDigest.Read(original, token, _ => Report()) == FileDigest.Read(copy, token, _ => Report());
            FileRevision.Require(source, first);
            FileRevision.Require(destination, second);
            if (same) Matching++;
            else
            {
                Different++;
                Note("Different content", destination);
            }
            _consecutiveErrors = 0;
        }
        catch (InvalidDataException) { Skip(source); }
        catch (Exception error) when (ReadFailed(error)) { Unavailable(source); }
    }

    private static string Identity(FileStream file, string root)
    {
        if (OperatingSystem.IsWindows() && (SyncPaths.ResolvedPath(file.SafeFileHandle) is not { } actual
            || !SyncPaths.Under(actual, root)))
            throw new InvalidDataException();
        var revision = FileRevision.ViewerVersion(file);
        return revision.Length != 0 ? revision : throw new InvalidDataException();
    }

    private static bool ReadFailed(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private void Skip(string path)
    {
        Manual++;
        Note("Check manually", path);
    }

    private void Unavailable(string path)
    {
        Unreadable++;
        if (++_consecutiveErrors >= 3) _stopped = true;
        Note("Unreadable pair", path);
    }

    private void Note(string kind, string path)
    {
        if (_examples.Count < ExampleLimit) _examples.Add($"{kind} · {path}");
    }

    private void Report()
    {
        if (progress is null || _update.ElapsedMilliseconds < 200) return;
        _update.Restart();
        progress.Report(Counts);
    }
}
