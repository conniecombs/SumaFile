using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

internal sealed record FilePartsDestination(string Folder, string Revision, string Output, long? Available)
{
    internal static FilePartsDestination Prepare(string parent, string name)
    {
        var folder = SyncPaths.Root(parent);
        if (!DropDestination.CanReceive(folder)) throw new InvalidDataException("Choose an ordinary folder.");
        SyncPaths.RequireDirectory(folder);
        var output = Path.Combine(folder, FilePartsPlan.OrdinaryName(name));
        RequireFreeName(output);
        var revision = FileRevision.Read(folder);
        if (revision.Length == 0) throw new IOException($"Cannot identify {folder}.");
        long? available = null;
        if (OperatingSystem.IsWindows() && NativePath.Win32Path(folder) is { } native
            && GetDiskFreeSpaceExW(native, out var bytes, IntPtr.Zero, IntPtr.Zero))
            available = (long)Math.Min(bytes, (ulong)long.MaxValue);
        return new(folder, revision, output, available);
    }

    internal static void RequireFreeName(string path)
    {
        TransferArtifacts.RequireOrdinaryPath(path);
        if (NativePath.Existence(path) != PathExistence.Missing)
            throw new IOException($"This name is taken or unavailable. Choose another name. {path}");
    }

    internal void Check()
    {
        if (!FileRevision.SameFolder(Folder, Revision)) throw new IOException("The output folder changed. Review it again.");
        RequireFreeName(Output);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceExW(string path, out ulong available, IntPtr total, IntPtr free);
}

// Stage a split set in a new sibling directory. Track the identities of files
// we created. Neither failure nor cancellation recursively deletes a directory.
internal sealed class PartsStage : IDisposable
{
    private readonly string _directory;
    private readonly string _revision;
    private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
    private SafeFileHandle? _hold;
    private bool _published;

    internal PartsStage(string directory)
    {
        _directory = Path.Combine(directory, $".sumafile-parts-{Guid.NewGuid():N}");
        if (OperatingSystem.IsWindows())
        {
            if (NativePath.Win32Path(_directory) is not { } path || !CreateDirectoryW(path, IntPtr.Zero))
                throw new IOException("Could not create a temporary parts folder at the destination.");
        }
        else Directory.CreateDirectory(_directory);
        _revision = FileRevision.Read(_directory);
        _hold = FileRevision.HoldFolder(_directory, _revision);
    }

    internal void Add(string name, Action<FileStream> write)
    {
        var path = Path.Combine(_directory, FilePartsPlan.OrdinaryName(name));
        var identity = "";
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 1,
            FileOptions.SequentialScan);
        try
        {
            identity = FileRevision.ReadIdentity(file);
            if (OperatingSystem.IsWindows() && identity.Length == 0) throw new IOException($"Cannot identify {name}.");
            write(file);
        }
        finally
        {
            file.Dispose();
            var revision = FileRevision.Read(path);
            if (revision.Length != 0 && (!OperatingSystem.IsWindows()
                || identity.Length > 0 && revision.StartsWith(identity, StringComparison.Ordinal)))
                _files.Add(path, revision);
        }
        if (!_files.ContainsKey(path)) throw new IOException($"The staged file changed. {name}");
    }

    internal string PublishJoined(FilePartsDestination destination, CancellationToken token)
    {
        var (path, revision) = _files.Single();
        using var hold = FileRevision.HoldForRename(path);
        FileRevision.RequireHeldName(hold, path, revision);
        destination.Check();
        token.ThrowIfCancellationRequested();
        FileRevision.RenameHeld(hold, path, destination.Output);
        FileRevision.RequireHeldName(hold, destination.Output);
        _files.Clear();
        var stamp = FileRevision.Read(destination.Output);
        var identity = revision[..(revision.IndexOf('.', revision.IndexOf('.') + 1) + 1)];
        return stamp.StartsWith(identity, StringComparison.Ordinal) ? stamp : "";
    }

    internal void Publish(FilePartsDestination destination, CancellationToken token)
    {
        int count = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(_directory))
        {
            token.ThrowIfCancellationRequested();
            if (!_files.TryGetValue(path, out var stamp)) throw new IOException("Unexpected file in the temporary folder.");
            FileRevision.Require(path, stamp);
            count++;
        }
        if (count != _files.Count) throw new IOException("The staged set changed during verification.");
        _hold?.Dispose();
        if (OperatingSystem.IsWindows() && !FileRevision.SameFolder(_directory, _revision))
            throw new IOException("The temporary folder changed.");
        destination.Check();
        token.ThrowIfCancellationRequested();
        Directory.Move(_directory, destination.Output);
        _published = true;
    }

    public void Dispose()
    {
        _hold?.Dispose();
        if (_published) return;
        try
        {
            using (FileRevision.HoldFolder(_directory, _revision))
            {
                foreach (var (path, revision) in _files)
                {
                    try
                    {
                        if (FileRevision.Read(path) == revision) FileRevision.DeleteConfirmed(path, revision);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            if (!OperatingSystem.IsWindows() || FileRevision.SameFolder(_directory, _revision))
                Directory.Delete(_directory, recursive: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr attributes);
}
