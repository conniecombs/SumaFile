namespace SimpleFile.Core;

/// <summary>A file's size and time of writing, as read from the disk.</summary>
public readonly record struct FileStampOnDisk(long Length, DateTime WrittenUtc)
{
    /// <summary>Reads the stamp outside the UI thread. A stalled provider may keep its
    /// worker until it responds, but only the bounded slots for that location are used.</summary>
    public static async Task<FileStampOnDisk?> ReadAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await PathProbe.Shared.ReadAsync(path, () => Of(path),
                TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    /// <summary>The stamp of the file at <paramref name="path"/>; null for a folder, or a file that is not there or cannot be read.</summary>
    public static FileStampOnDisk? Of(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStampOnDisk(info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }
}

/// <summary>Whether the preview pane loads the file it shows again after the watcher reported a change of it.</summary>
public static class PreviewReload
{
    /// <summary>How long the file has to be left alone before it is loaded again: a file being written changes many times.</summary>
    public static readonly TimeSpan QuietFor = TimeSpan.FromMilliseconds(600);

    /// <summary>
    /// True when the file is there and is not the one that was loaded, by size or time. A change reported for a
    /// file that is as it was starts no load, so that loading a preview can never feed itself.
    /// </summary>
    public static bool Needed(FileStampOnDisk? loaded, FileStampOnDisk? now) => now is not null && now != loaded;
}
