namespace SimpleFile.Core;

/// <summary>Removes a folder only when nothing is in it.</summary>
public static class EmptyFolder
{
    /// <summary>
    /// Removes the folder at <paramref name="path"/> when it holds nothing. Returns true when nothing is left
    /// at the path, which includes a folder that was not there. Returns false when the folder stays: it holds
    /// something, or the system refused to remove it. The file system does the check and the removal as one
    /// step, so an item put into the folder at any moment keeps it. A file is never removed.
    /// <para>
    /// A link to a folder (a junction, a symbolic link) is removed as a link, which the file system does whatever
    /// the folder it points to holds. So a link is removed only when that folder is empty: it is how the user
    /// reaches what is in it. That check and the removal are two steps.
    /// </para>
    /// </summary>
    public static bool Remove(string path)
    {
        path = Path.GetFullPath(path);
        if (TransferArtifacts.IsRecoveryPath(path))
            return NativePath.Existence(path) == PathExistence.Missing;
        if (IsLinkToAFolderThatHoldsSomething(path))
        {
            return false;
        }

        try
        {
            Directory.Delete(path, recursive: false);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return !File.Exists(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperatingSystem.IsWindows() && RemoveReadOnly(path);
        }
    }

    private static bool IsLinkToAFolderThatHoldsSomething(string path)
    {
        try
        {
            var folder = new DirectoryInfo(path);
            if (!folder.Exists || folder.LinkTarget is null)
            {
                return false;
            }

            return Directory.EnumerateFileSystemEntries(path).Any();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // What it points to cannot be looked into: it may hold something.
            return true;
        }
    }

    // Windows refuses to remove a folder marked read-only, and it marks every folder that has a custom icon.
    private static bool RemoveReadOnly(string path)
    {
        try
        {
            var folder = new DirectoryInfo(path);
            if (!folder.Exists || (folder.Attributes & FileAttributes.ReadOnly) == 0)
            {
                return false;
            }

            folder.Attributes &= ~FileAttributes.ReadOnly;
            try
            {
                // Not recursive: a folder that holds something is still refused.
                folder.Delete();
                return true;
            }
            catch
            {
                folder.Attributes |= FileAttributes.ReadOnly;
                throw;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
