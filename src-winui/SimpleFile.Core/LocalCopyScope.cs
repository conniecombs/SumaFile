namespace SimpleFile.Core;

// Path checks on a saved ticket must work even if the user has since moved
// a folder. Only a live operation takes handles and checks folder identities.
internal sealed class LocalCopyScope : IDisposable
{
    private readonly Stack<IDisposable> _pins = new();
    private const int MaxDepth = 32;

    internal static bool IsFolder(string root, string path)
    {
        if (path == root) return true;
        if (!path.StartsWith(root + "\\", StringComparison.Ordinal)) return false;
        var parts = path[(root.Length + 1)..].Split('\\');
        return parts.Length <= MaxDepth && parts.All(ValidPart);
    }

    private static bool ValidPart(string name) => name.Length <= 255 && SyncPaths.ValidPart(name)
        && !name.Any(char.IsControl) && !SyncPaths.Leftover(name);

    internal static bool Accepts(string input, string output, string source, string folder)
    {
        var name = Path.GetFileName(source);
        return ValidPart(name) && Path.GetDirectoryName(source) is { } parent &&
            IsFolder(input, parent) && IsFolder(output, folder) && source == Path.Combine(parent, name);
    }

    internal static bool Nested(string profile, string source, string destination)
    {
        var workspace = Path.GetDirectoryName(profile)!;
        var input = Path.Combine(workspace, "input");
        var output = Path.Combine(workspace, "output");
        var name = Path.GetFileName(source);
        if (SyncPaths.ValidPart(name) && source == Path.Combine(input, name) &&
            destination == Path.Combine(output, name)) return false;
        if (Path.GetDirectoryName(destination) is not { } folder || !Accepts(input, output, source, folder)
            || destination != Path.Combine(folder, name))
            throw new InvalidDataException("Choose matching file names under the engine input and output folders.");
        return true;
    }

    internal static LocalCopyScope Hold(string profile, params string[] folders)
    {
        var scope = new LocalCopyScope();
        try
        {
            var held = new HashSet<string>(StringComparer.Ordinal);
            var root = Path.GetDirectoryName(profile)!;
            foreach (var path in folders)
            {
                if (!IsFolder(Path.Combine(root, "input"), path) && !IsFolder(Path.Combine(root, "output"), path))
                    throw new InvalidDataException("The folder is outside the copy workspace.");
                foreach (var folder in PilotInventory.Ancestors(path))
                    if (held.Add(folder)) scope._pins.Push(folder.Length > root.Length
                        ? FileRevision.HoldCopyFolder(folder) : PilotInventory.PinFolder(folder));
            }
            return scope;
        }
        catch { scope.Dispose(); throw; }
    }

    // Match the NTFS handle identity and creation time in the service.
    // Changes to sibling files do not change these fields.
    internal static string Identity(string file)
    {
        var parts = FileRevision.Read(Path.GetDirectoryName(file)!).Split('.');
        if (parts.Length != 6 || parts[1] == "0" || parts[2] != "0" || parts[3] == "0")
            throw new IOException("The copy folder has no stable identity.");
        return string.Join(".", parts.Take(4));
    }

    public void Dispose()
    {
        while (_pins.TryPop(out var pin)) pin.Dispose();
    }
}

internal static partial class FileRevision
{
    internal static IDisposable HoldCopyFolder(string path)
    {
        // An attributes-only open does not reliably participate in Windows
        // delete sharing. Request list access and keep the actual handle.
        const uint listAndReadAttributes = 0x81, openExisting = 3, directorySelf = 0x02200000;
        var native = NativePath.VerbatimForm(path);
        var handle = CreateFileW(native, listAndReadAttributes, (uint)FileShare.ReadWrite,
            IntPtr.Zero, openExisting, directorySelf, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)
                || ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory
                || !native.Equals(SyncPaths.ResolvedPath(handle), StringComparison.OrdinalIgnoreCase))
                throw new IOException("The selected folder is unavailable, linked or aliased.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }
}
