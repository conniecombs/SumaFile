using SimpleFile.Ipc;

namespace SimpleFile.Core;

// Path checks on a saved ticket must work even if the user has since moved
// a folder. Only a live operation takes handles and checks folder identities.
internal sealed class LocalCopyScope : IDisposable
{
    private readonly Stack<IDisposable> _pins = new();
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);
    private readonly string _root;
    private readonly string _output;
    private const int MaxDepth = 32;

    private LocalCopyScope(string profile, string? output = null)
    {
        _root = Path.GetDirectoryName(profile)!;
        _output = output ?? Path.Combine(_root, "output");
    }

    internal static bool IsFolder(string root, string path)
    {
        if (path == root) return true;
        if (!path.StartsWith(root + "\\", StringComparison.Ordinal)) return false;
        var parts = path[(root.Length + 1)..].Split('\\');
        return parts.Length <= MaxDepth && parts.All(ValidPart);
    }

    internal static bool ValidPart(string name) => name.Length <= 255 && SyncPaths.ValidPart(name)
        && !name.Any(char.IsControl) && !SyncPaths.Leftover(name);

    // A pending engine claim follows its leaf even if a parent was renamed
    // (admission::pending_overlap). Wait for that row before starting a
    // sibling with the same leaf or an overlapping folder. The service still
    // arbitrates all live and unresolved claims, including other windows.
    internal static bool MayShareClaim(string left, string right)
    {
        static bool ContainsLeaf(ReadOnlySpan<char> path, ReadOnlySpan<char> leaf)
        {
            foreach (var part in path.Split('\\'))
                if (path[part].Equals(leaf, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        return ContainsLeaf(left, Path.GetFileName(right.AsSpan())) ||
            ContainsLeaf(right, Path.GetFileName(left.AsSpan()));
    }

    // Match the service's private_leaf, including NTFS case aliases. Apply
    // this to new selections only, so older tickets can still be inspected.
    internal static bool IsPrivateFile(string path)
    {
        const string prefix = ".sumafile-";
        var name = Path.GetFileName(path);
        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var suffix = Path.GetExtension(name);
        return (suffix.Equals(".undo", StringComparison.OrdinalIgnoreCase) ||
            suffix.Equals(".original", StringComparison.OrdinalIgnoreCase) ||
            suffix.Equals(".ready", StringComparison.OrdinalIgnoreCase)) &&
            name.Length == prefix.Length + 32 + suffix.Length &&
            name.Substring(prefix.Length, 32).All(char.IsAsciiHexDigit);
    }

    // Companion to scope::retained. Each rename must stay on its volume.
    internal enum Retained { Copy, Replaced, Moved }

    internal static bool OutsideProfileVolume(string profile, string item) =>
        BackgroundTransfers.IsProfile(profile) &&
        !string.Equals(Path.GetPathRoot(profile), Path.GetPathRoot(item), StringComparison.OrdinalIgnoreCase);

    internal static string RetainedPath(string profile, Guid id, string item, Retained kind)
    {
        var (prefix, suffix) = kind switch
        {
            Retained.Copy => ("undo", "undo"),
            Retained.Replaced => ("replace", "original"),
            Retained.Moved => ("move", "original"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return OutsideProfileVolume(profile, item)
            ? Path.Combine(Path.GetDirectoryName(item)!, $".sumafile-{id:N}.{suffix}")
            : Path.Combine(profile, $"{prefix}-{id:N}.kept");
    }

    internal static void RequireSelectable(string source, string destination)
    {
        if (IsPrivateFile(source) || IsPrivateFile(destination))
            throw new InvalidDataException("The file name is reserved for transfer recovery.");
    }

    // A missing parent, inaccessible disk or uninspectable entry is never
    // permission to create. Only the last path component may be absent.
    internal static bool Vacant(string path)
    {
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
    }

    internal static bool Accepts(string input, string output, string source, string folder) =>
        !IsPrivateFile(source) && Fits(input, output, source, folder);

    private static bool Fits(string input, string output, string source, string folder)
    {
        var name = Path.GetFileName(source);
        return ValidPart(name) && Path.GetDirectoryName(source) is { } parent &&
            IsFolder(input, parent) && IsFolder(output, folder) && source == Path.Combine(parent, name);
    }

    // Reading a v10 ticket must remain possible after the external drive
    // disappears. This check is lexical only, even for a missing drive.
    private static string VerifiedRoot(string profile, string source, string destination)
    {
        if (BackgroundTransfers.IsProfile(profile))
        {
            BackgroundTransfers.CheckPair(Path.GetDirectoryName(profile)!, source, destination);
            return Path.GetDirectoryName(destination)!;
        }
        static bool DrivePath(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0])
            && path[1] == ':' && path[2] == '\\';
        if (!DrivePath(profile) || !DrivePath(destination) || !char.IsAsciiLetterUpper(destination[0]) ||
            Path.GetFileName(profile) != "profile" || !profile[3..].Split('\\').All(SyncPaths.ValidPart))
            throw new InvalidDataException("Expected a local pilot drive and profile.");
        var workspace = Path.GetDirectoryName(profile)!;
        var input = Path.Combine(workspace, "input");
        var output = Path.Combine(destination[0] + workspace[1..], "output");
        var name = Path.GetFileName(source);
        if (Path.GetDirectoryName(destination) is not { } folder || name.TrimEnd() != name ||
            !Fits(input, output, source, folder) || destination != Path.Combine(folder, name))
            throw new InvalidDataException("Choose matching names in the pilot input and output folders.");
        return output;
    }

    internal static string VerifiedMoveOutput(string profile, string source, string destination, string? authorizedDrive)
    {
        var output = VerifiedRoot(profile, source, destination);
        RequireSelectable(source, destination);
        if (!BackgroundTransfers.IsProfile(profile) && output[0] != char.ToUpperInvariant(profile[0]) &&
            authorizedDrive != output[0].ToString())
            throw new InvalidDataException("The selected drive is not enabled for verified moves.");
        return output;
    }

    // Only a fenced snapshot can inspect several drives in one process.
    // Validate the entire list before permitting even its first entry.
    internal static string VerifiedMoveSnapshotOutput(string profile, string source, string destination,
        string? authorizedDrive, string? maintenanceDrives)
    {
        if (maintenanceDrives is null) return VerifiedMoveOutput(profile, source, destination, authorizedDrive);
        const string invalid = "Use distinct uppercase drive letters separated by commas for maintenance.";
        if (maintenanceDrives.Length > 26 + 25) throw new InvalidDataException(invalid);
        var drives = new HashSet<char>();
        foreach (var item in maintenanceDrives.Split(','))
        {
            if (item.Length != 1 || !char.IsAsciiLetterUpper(item[0]) || !drives.Add(item[0]))
                throw new InvalidDataException(invalid);
        }
        // An explicit maintenance list replaces the live setting. The shared
        // lexical checks still restrict each ticket to its exact output tree.
        var selected = destination.Length > 0 && drives.Contains(destination[0]) ? destination[..1] : null;
        return VerifiedMoveOutput(profile, source, destination, selected);
    }

    internal static bool Nested(string profile, string source, string destination,
        bool alternate = false, bool replace = false, bool verifiedMove = false)
    {
        if (BackgroundTransfers.IsProfile(profile))
        {
            if (alternate && replace || verifiedMove && (alternate || replace))
                throw new InvalidDataException("Incompatible transfer choices.");
            BackgroundTransfers.CheckPair(Path.GetDirectoryName(profile)!, source, destination, alternate);
            return true;
        }
        if (verifiedMove)
        {
            if (alternate || replace) throw new InvalidDataException("A verified move cannot resolve a copy conflict.");
            _ = VerifiedRoot(profile, source, destination);
            return true;
        }
        var workspace = Path.GetDirectoryName(profile)!;
        var input = Path.Combine(workspace, "input");
        var output = Path.Combine(workspace, "output");
        var name = Path.GetFileName(source);
        // Flat replacements also bind both parent identities. Resolve the
        // output from the exact input name, never a case-insensitive alias.
        if (replace)
        {
            if (alternate || name.TrimEnd() != name || Path.GetDirectoryName(destination) is not { } target ||
                !Fits(input, output, source, target) || destination != Path.Combine(target, name))
                throw new InvalidDataException("Replacement requires matching file names in input and output.");
            return true;
        }
        if (alternate)
        {
            var other = Path.GetFileName(destination);
            if (Path.GetDirectoryName(destination) is not { } parent ||
                !Fits(input, output, source, parent) || !ValidPart(other) ||
                name.TrimEnd() != name || other.TrimEnd() != other ||
                other.Equals(name, StringComparison.OrdinalIgnoreCase) || destination != Path.Combine(parent, other))
                throw new InvalidDataException("Keep both requires a different file name in the output folder.");
            return true;
        }
        if (SyncPaths.ValidPart(name) && source == Path.Combine(input, name) &&
            destination == Path.Combine(output, name)) return false;
        if (Path.GetDirectoryName(destination) is not { } folder || !Fits(input, output, source, folder)
            || destination != Path.Combine(folder, name))
            throw new InvalidDataException("Choose matching file names under the engine input and output folders.");
        return true;
    }

    // Parent paths are checked separately, including aliases. The final
    // spelling on both handles must match the user's exact selection.
    internal static bool ExactPair(FileStream source, FileStream existing, string path)
    {
        var leaf = Path.GetFileName(path);
        return leaf.TrimEnd() == leaf &&
            Path.GetFileName(SyncPaths.ResolvedPath(source.SafeFileHandle)) == leaf &&
            Path.GetFileName(SyncPaths.ResolvedPath(existing.SafeFileHandle)) == leaf;
    }

    // An alternate name requires parent checks even without subfolders.
    // A matching leaf replacement is identified by its ticket, not by its path.
    internal static bool RequiresParents(string profile, LocalCopyReceipt receipt) =>
        Nested(profile, receipt.Source, receipt.Destination,
            !Path.GetFileName(receipt.Source).Equals(Path.GetFileName(receipt.Destination), StringComparison.Ordinal),
            verifiedMove: receipt.Reason == "verifiedMove");

    internal static LocalCopyScope Hold(string profile, params string[] folders) =>
        new LocalCopyScope(profile).PinAll(folders);

    internal static LocalCopyScope HoldVerifiedMove(string profile, string source, string destination) =>
        HoldMoveFolders(profile, source, destination, LocalCopyPilot.RequireVerifiedMoveScope(profile, source, destination));

    internal static LocalCopyScope HoldVerifiedMoveSnapshot(string profile, string source, string destination) =>
        HoldMoveFolders(profile, source, destination, LocalCopyPilot.RequireVerifiedMoveSnapshotScope(profile, source, destination));

    private static LocalCopyScope HoldMoveFolders(string profile, string source, string destination, string output) =>
        new LocalCopyScope(profile, output).PinAll([Path.GetDirectoryName(source)!, Path.GetDirectoryName(destination)!]);

    private LocalCopyScope PinAll(string[] folders)
    {
        try
        {
            foreach (var path in folders) Pin(path);
            return this;
        }
        catch { Dispose(); throw; }
    }

    // Pin each directory once, including siblings discovered later in a
    // bounded walk. Keep every parent stable until preflight completes.
    internal void Pin(string path)
    {
        var background = BackgroundTransfers.IsWorkspace(_root);
        if (background)
        {
            BackgroundTransfers.CheckPath(_root, path, folder: true);
            BackgroundTransfers.RequireVolume(path, selectedData: true);
        }
        else if (!IsFolder(Path.Combine(_root, "input"), path) && !IsFolder(_output, path))
            throw new InvalidDataException("The folder is outside the copy workspace.");
        foreach (var folder in PilotInventory.Ancestors(path))
        {
            if (_held.Contains(folder)) continue;
            _pins.Push(background || folder.Length > _root.Length
                ? FileRevision.HoldCopyFolder(folder) : PilotInventory.PinFolder(folder));
            _held.Add(folder);
        }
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
    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadCopyCaseFlags(Microsoft.Win32.SafeHandles.SafeFileHandle handle, uint kind,
        out uint flags, uint size);

    internal static IDisposable HoldCopyFolder(string path, bool exactLeaf = false)
    {
        // An attributes-only open does not reliably participate in Windows
        // delete sharing. Request list access and keep the actual handle.
        const uint listAndReadAttributes = 0x81, openExisting = 3, directorySelf = 0x02200000;
        var native = NativePath.VerbatimForm(path);
        var handle = CreateFileW(native, listAndReadAttributes, (uint)FileShare.ReadWrite,
            IntPtr.Zero, openExisting, directorySelf, IntPtr.Zero);
        try
        {
            const uint fileCaseSensitiveInfo = 23;
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)
                || ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory
                || !ReadCopyCaseFlags(handle, fileCaseSensitiveInfo, out var flags, sizeof(uint)) || flags != 0
                || !native.Equals(SyncPaths.ResolvedPath(handle), StringComparison.OrdinalIgnoreCase)
                || exactLeaf && Path.GetFileName(native) != Path.GetFileName(SyncPaths.ResolvedPath(handle)))
                throw new IOException($"Folder unavailable, linked, aliased or case-sensitive. Check {path}.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }
}
