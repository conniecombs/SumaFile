namespace SimpleFile.Core;

internal sealed partial class ExplorerEngineRoute
{
    internal const int FolderLimit = 64;

    // This command selects files. It never creates directories or claims
    // that a directory tree has been committed as one operation.
    internal Task<TransferOperationViewModel[]> EnqueueFolderAsync(TransferManagerViewModel manager,
        string sourceFolder, string destinationParent, TransferTarget? chosen,
        Func<EngineConflictReview, Task<bool>>? review = null)
    {
        if (sourceFolder == Input || !LocalCopyScope.IsFolder(Input, sourceFolder) ||
            !LocalCopyScope.IsFolder(Output, destinationParent) ||
            chosen is not null && chosen.Path != destinationParent)
            throw new InvalidOperationException("Select one input folder and an existing output folder.");

        var target = Path.Combine(destinationParent, Path.GetFileName(sourceFolder));
        if (!LocalCopyScope.IsFolder(Output, target))
            throw new InvalidOperationException("The matching output folder is outside the supported path depth.");
        return PrepareAsync(manager, chosen, sourceFolder, destinationParent, 1, review,
            (pins, ct) => InspectFolderTree(sourceFolder, target, pins, ct));
    }

    private List<Selection> InspectFolderTree(string source, string target, LocalCopyScope pins, CancellationToken ct)
    {
        var files = new List<Selection>();
        var folders = new List<(string Path, string Revision)>();
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false,
        };

        void Walk(string from, string to)
        {
            ct.ThrowIfCancellationRequested();
            if (folders.Count >= FolderLimit)
                throw new InvalidOperationException($"Choose a tree with at most {FolderLimit} folders.");
            if (!LocalCopyScope.IsFolder(Input, from) || !LocalCopyScope.IsFolder(Output, to))
                throw new InvalidOperationException("A folder name or path depth is unsupported.");

            pins.Pin(from);
            pins.Pin(to);
            var version = FileRevision.Read(from);
            if (version.Length == 0) throw new IOException($"Cannot identify the input folder {from}.");
            folders.Add((from, version));
            int before = files.Count;
            // One level at a time. Check each child before it can become
            // an enumeration root. Do not hide inaccessible or system items.
            foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos("*", options))
            {
                ct.ThrowIfCancellationRequested();
                if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                    throw new IOException($"Cannot copy a link, offline item or device. Check {entry.FullName}.");
                if (entry is DirectoryInfo)
                {
                    Walk(entry.FullName, Path.Combine(to, entry.Name));
                    continue;
                }
                if (files.Count >= SelectionLimit)
                    throw new InvalidOperationException($"Choose a tree containing at most {SelectionLimit} files.");
                if (!LocalCopyScope.Accepts(Input, Output, entry.FullName, to))
                    throw new IOException($"Cannot copy this file name. Check {entry.FullName}.");
                files.Add(InspectFile(entry.FullName, to));
            }
            if (files.Count == before)
                throw new InvalidOperationException($"This command copies files only. The folder {from} is empty.");
        }

        Walk(source, target);
        // Directory pins prevent alias swaps, but do not stop changes to
        // membership. Reject observed drift before submitting the first row.
        foreach (var (path, revision) in folders)
        {
            ct.ThrowIfCancellationRequested();
            if (FileRevision.Read(path) != revision)
                throw new IOException($"The input folder changed during selection. Check {path}.");
        }
        files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Source, b.Source));
        return files;
    }
}
