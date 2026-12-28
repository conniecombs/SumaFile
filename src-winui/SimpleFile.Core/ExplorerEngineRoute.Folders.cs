namespace SimpleFile.Core;

internal sealed partial class ExplorerEngineRoute
{
    internal const int FolderLimit = 64;

    // The original files-only command still requires existing directories.
    // Creating a tree requires a separate, explicit review of every new name.
    internal Task<TransferOperationViewModel[]> EnqueueFolderAsync(TransferManagerViewModel manager,
        string sourceFolder, string destinationParent, TransferTarget? chosen,
        Func<EngineConflictReview, Task<bool>>? review = null, EngineFolderRequest? folders = null,
        Func<bool>? stillCurrent = null) =>
        PrepareFolderAsync(manager, sourceFolder, destinationParent, chosen, new(review, null, stillCurrent, folders));

    internal Task<TransferOperationViewModel[]> EnqueueMoveFolderAsync(TransferManagerViewModel manager,
        string sourceFolder, string destinationParent, Func<IReadOnlyList<EngineMoveItem>, Task<bool>> confirm,
        Func<bool>? stillCurrent = null, EngineFolderRequest? folders = null)
    {
        ArgumentNullException.ThrowIfNull(confirm);
        return PrepareFolderAsync(manager, sourceFolder, destinationParent, null, new(null, confirm, stillCurrent, folders));
    }

    private Task<TransferOperationViewModel[]> PrepareFolderAsync(TransferManagerViewModel manager,
        string sourceFolder, string destinationParent, TransferTarget? chosen,
        SelectionReview decisions)
    {
        var folders = decisions.Folders;
        if (folders is not null && (Browser is null || decisions.Current is null))
            throw new InvalidOperationException("Creating a tree requires a reviewed background transfer.");
        if (sourceFolder == Input || !LocalCopyScope.IsFolder(Input, sourceFolder) ||
            !LocalCopyScope.IsFolder(Output, destinationParent) ||
            chosen is not null && chosen.Path != destinationParent)
            throw new InvalidOperationException("Select one input folder and an existing output folder.");

        var target = Path.Combine(destinationParent, Path.GetFileName(sourceFolder));
        if (!LocalCopyScope.IsFolder(Output, target))
            throw new InvalidOperationException("The matching output folder is outside the supported path depth.");
        return PrepareAsync(manager, chosen, sourceFolder, destinationParent, folders is null ? 1 : 0, decisions,
            (pins, ct) => InspectFolderTree(sourceFolder, target, pins, ct, decisions.Move is not null, folders is not null));
    }

    private SelectionBatch InspectFolderTree(string source, string target, LocalCopyScope pins, CancellationToken ct,
        bool move, bool allowCreation)
    {
        var files = new List<Selection>();
        var folders = new List<Branch>();
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false,
        };

        string CheckFolder(string path)
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                throw new IOException($"Cannot transfer through a link, offline folder or device. Check {path}.");
            var version = FileRevision.Read(path);
            if (version.Length == 0) throw new IOException($"Cannot identify the folder {path}.");
            return version;
        }

        void Walk(string from, string to, bool parentMissing = false)
        {
            ct.ThrowIfCancellationRequested();
            if (folders.Count >= FolderLimit)
                throw new InvalidOperationException($"Choose a tree with at most {FolderLimit} folders.");
            if (!LocalCopyScope.IsFolder(Input, from) || !LocalCopyScope.IsFolder(Output, to))
                throw new InvalidOperationException("A folder name or path depth is unsupported.");

            pins.Pin(from);
            var missing = parentMissing || allowCreation && LocalCopyScope.Vacant(to);
            if (missing) LocalCopyPilot.RequireFolderPair(_profile, from, to);
            else pins.Pin(to);
            var fromParent = LocalCopyScope.Identity(from);
            var toParent = parentMissing ? null : LocalCopyScope.Identity(to);
            if (missing && toParent is not null)
                new TransferParents(fromParent, toParent).RequireFolderDrives(from, to);
            folders.Add(new(from, to, CheckFolder(from), missing ? null : CheckFolder(to), fromParent, toParent));
            int before = files.Count;
            // One level at a time. Check each child before it can become
            // an enumeration root. Do not hide inaccessible or system items.
            foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos("*", options))
            {
                ct.ThrowIfCancellationRequested();
                if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0)
                    throw new IOException($"Cannot transfer a link, offline item or device. Check {entry.FullName}.");
                if (entry is DirectoryInfo)
                {
                    Walk(entry.FullName, Path.Combine(to, entry.Name), missing);
                    continue;
                }
                if (files.Count >= SelectionLimit)
                    throw new InvalidOperationException($"Choose a tree containing at most {SelectionLimit} files.");
                if (!LocalCopyScope.Accepts(Input, Output, entry.FullName, to))
                    throw new IOException($"Cannot transfer this file name. Check {entry.FullName}.");
                if (allowCreation)
                    BackgroundTransfers.CheckPair(Path.GetDirectoryName(_profile)!, entry.FullName, Path.Combine(to, entry.Name));
                files.Add(missing ? InspectPendingFile(entry.FullName, to, move) : InspectFile(entry.FullName, to, move));
            }
            if (!allowCreation && files.Count == before)
                throw new InvalidOperationException($"This command transfers files only. The folder {from} is empty.");
        }

        Walk(source, target);
        // Directory pins prevent alias swaps, but do not stop changes to
        // membership. Reject observed drift before submitting the first row.
        foreach (var branch in folders)
        {
            ct.ThrowIfCancellationRequested();
            if (FileRevision.Read(branch.Source) != branch.Revision)
                throw new IOException($"The input folder changed during selection. Check {branch.Source}.");
        }
        files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Source, b.Source));
        if (move && files.Count == 0)
            throw new InvalidOperationException("There are no files to move. Use Copy folder contents to create empty folders.");
        if (files.Count == 0 && folders.All(branch => !branch.Missing))
            throw new InvalidOperationException("The matching folders already exist and there are no files to copy.");
        if (folders.Any(branch => branch.Missing) && !PilotInstallation.SupportsFolderCreation(_profile))
            throw new InvalidDataException("This installation cannot read folder creation tickets.");
        return new(files, [.. folders.OrderBy(branch => branch.Source, StringComparer.Ordinal)]);
    }
}
