using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Bind a cleanup row to its scan. A duplicate listed under Large files gets exactly the
/// same keeper and content checks as the row under Duplicates. Never downgrade a damaged
/// or older duplicate result to removal by path.
/// </summary>
internal sealed class CleanupSelection
{
    private readonly CleanupFile? _largeFile;
    internal DuplicateGroupToCheck? Duplicate { get; }

    private CleanupSelection(CleanupFile file) =>
        _largeFile = new CleanupFile { Path = file.Path, Size = file.Size, Revision = file.Revision };

    internal CleanupFile LargeFile => _largeFile ?? throw Unavailable();
    private CleanupSelection(DuplicateGroupToCheck group) => Duplicate = group;

    internal static CleanupSelection FromScan(CleanupResult scan, string path)
    {
        if (string.IsNullOrEmpty(path)) throw Unavailable();
        var found = scan.Duplicates.SingleOrDefault(group => group.Files.Contains(path, StringComparer.Ordinal));
        if (found is null)
        {
            var file = scan.LargeFiles.SingleOrDefault(entry => entry.Path == path);
            if (file is null || string.IsNullOrEmpty(file.Revision)) throw Unavailable();
            return new CleanupSelection(file);
        }

        if (found.Hash.Length != 64 || !found.Hash.All(char.IsAsciiHexDigit)
            || found.Size == 0 || found.Files.Count < 2 || found.Files.Count != found.ModifiedMs.Count
            || found.Files.Any(string.IsNullOrEmpty)
            || found.Files.Distinct(StringComparer.Ordinal).Count() != found.Files.Count)
            throw Unavailable();

        var check = new DuplicateGroupToCheck { Hash = "sha256:" + found.Hash.ToLowerInvariant() };
        for (var index = 0; index < found.Files.Count; index++)
        {
            var name = found.Files[index];
            var targets = name == path ? check.ActOn : check.Keep;
            targets.Add(new DuplicateFileAsScanned
            {
                Path = name,
                Size = found.Size,
                ModifiedMs = found.ModifiedMs[index],
            });
        }
        return new CleanupSelection(check);
    }

    internal void RequireUnchangedLargeFile()
    {
        if (_largeFile is not { Revision: { Length: > 0 } revision } file) throw Unavailable();
        var current = new FileInfo(file.Path);
        if (!current.Exists || (current.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0
            || (ulong)current.Length != file.Size)
            throw new IOException($"Left {file.Path} in place. It changed or can no longer be read. Scan the folder again.");
        FileRevision.Require(file.Path, revision);
    }

    private static IOException Unavailable() =>
        new("This cleanup result is incomplete. Scan the folder again before removing this file.");
}
