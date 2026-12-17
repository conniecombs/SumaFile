using System.IO.Enumeration;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

internal static class SyncPaths
{
    internal const string Versions = ".sumafile-versions";
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();

    internal static bool Under(string path, string root) => path.Equals(root, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static string ReportFolder(string directory, string left, string right, string resolvedLeft, string resolvedRight)
    {
        var folder = Root(directory);
        var actual = VerifyRoot(folder);
        if (Under(folder, left) || Under(folder, right) || Under(actual, resolvedLeft) || Under(actual, resolvedRight))
            throw new IOException("Choose a report folder outside both sync locations.");
        return folder;
    }

    internal static string Root(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("Choose an absolute folder on a local drive, mapped drive, or network share.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (full.StartsWith(@"\\?\", StringComparison.Ordinal) || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("Device paths cannot be synced.");
        var suffix = full[Path.GetPathRoot(full)!.Length..];
        if (suffix.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Any(part => !ValidPart(part)
            || part.Equals(Versions, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Choose an ordinary folder outside the sync versions folder.");
        return full;
    }

    internal static bool ValidPart(string part)
    {
        if (string.IsNullOrWhiteSpace(part) || part.EndsWith('.') || part.EndsWith(' ') || part.IndexOfAny(Invalid) != -1)
            return false;
        var stem = part.AsSpan();
        var dot = stem.IndexOf('.');
        if (dot >= 0) stem = stem[..dot];
        stem = stem.TrimEnd();
        if (stem.Length is not (3 or 4 or 6 or 7)) return true;
        return stem.ToString().ToUpperInvariant() is not ("CON" or "AUX" or "PRN" or "NUL" or "CONIN$" or "CONOUT$")
            && !(stem.Length == 4 && "123456789¹²³".Contains(stem[3])
                && (stem[..3].Equals("COM", StringComparison.OrdinalIgnoreCase) || stem[..3].Equals("LPT", StringComparison.OrdinalIgnoreCase)));
    }

    // Windows limits a component to 255 UTF-16 code units on the usual
    // filesystems. Leave the extension intact when the new suffix fits.
    internal static string WithSuffix(string name, string suffix)
    {
        var extension = Path.GetExtension(name);
        if (extension.Length == name.Length || extension.Length + suffix.Length >= 255)
            extension = "";
        var stem = name[..^extension.Length];
        var limit = 255 - suffix.Length - extension.Length;
        if (stem.Length > limit)
        {
            // Do not split a surrogate pair or a letter from its combining marks.
            var end = System.Globalization.StringInfo.ParseCombiningCharacters(stem).Last(i => i <= limit);
            stem = stem[..end];
        }
        return stem + suffix + extension;
    }

    internal static string Resolve(string root, string relative, bool versions = false)
    {
        if (Path.IsPathRooted(relative) || relative.Split('\\').Any(p => !ValidPart(p)
            || !versions && p.Equals(Versions, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Unsafe relative path {relative}");
        var full = Path.GetFullPath(Path.Combine(root, relative));
        if (!Under(full, root) || full.Equals(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The item is outside this folder pair. {relative}");
        return full;
    }

    internal static bool Leftover(string name) => name.Equals(Versions, StringComparison.OrdinalIgnoreCase)
        || name.StartsWith('.') && (name.EndsWith(".sumafile-partial", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".sumafile-partial.state", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".sumafile-replace-backup", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".sumafile-recycle-check-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".sumafile-sync-", StringComparison.OrdinalIgnoreCase));

    internal static bool Ignored(string[] patterns, string relative, string name, bool directory)
    {
        foreach (var pattern in patterns)
        {
            if (!directory && pattern.EndsWith('\\')) continue;
            var glob = pattern.TrimEnd('\\');
            if (FileSystemName.MatchesSimpleExpression(glob, glob.Contains('\\') ? relative : name, ignoreCase: true))
                return true;
        }
        return false;
    }

    internal static void RequireDirectory(string path, bool includeHidden = true)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new IOException($"Expected an ordinary folder without a link or junction. {path}");
        if (!includeHidden && (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            throw new IOException($"A parent folder became hidden or protected. Left its contents in place. {path}");
    }

    internal static bool Missing(Exception e) => e is FileNotFoundException or DirectoryNotFoundException;

    // Validate ancestors in order. Avoid File.Exists/Directory.Exists, which also
    // return false when a location becomes inaccessible.
    internal static bool CheckParents(string root, string full, bool create = false, bool includeHidden = true)
    {
        if (!Under(full, root)) throw new InvalidDataException("Sync path escaped its root.");
        var path = root;
        RequireDirectory(path);
        var relative = Path.GetRelativePath(root, full);
        var parts = relative.Split(Path.DirectorySeparatorChar);
        for (var index = 0; index < parts.Length - 1; index++)
        {
            if (!ValidPart(parts[index])) throw new InvalidDataException("Invalid sync path.");
            path = Path.Combine(path, parts[index]);
            try { RequireDirectory(path, includeHidden); }
            catch (IOException e) when (Missing(e))
            {
                if (!create) return false;
                Directory.CreateDirectory(path);
                RequireDirectory(path, includeHidden);
            }
        }
        return true;
    }

    internal static SyncStamp Stamp(FileSystemInfo item)
    {
        var attrs = item.Attributes;
        if (attrs == (FileAttributes)(-1)) throw new FileNotFoundException("An entry disappeared during scanning.", item.FullName);
        bool directory = attrs.HasFlag(FileAttributes.Directory);
        if (attrs.HasFlag(FileAttributes.ReparsePoint))
        {
            var target = item.LinkTarget ?? throw new IOException($"Unsupported reparse point. {item.FullName}");
            return new(directory ? SyncEntryKind.DirectoryLink : SyncEntryKind.FileLink, 0, item.LastWriteTimeUtc.Ticks,
                item.CreationTimeUtc.Ticks, target);
        }
        if (directory) return new(SyncEntryKind.Directory, 0, 0, item.CreationTimeUtc.Ticks);
        return new(SyncEntryKind.File, ((FileInfo)item).Length, item.LastWriteTimeUtc.Ticks, item.CreationTimeUtc.Ticks);
    }

    internal static SyncStamp Current(string root, string full, bool includeHidden = true)
    {
        if (!CheckParents(root, full, includeHidden: includeHidden)) return default;
        FileAttributes attributes;
        try { attributes = File.GetAttributes(full); }
        catch (IOException e) when (Missing(e)) { return default; }
        if (!includeHidden && (attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0)
            throw new IOException($"This item became hidden or protected after the preview. Left in place. {full}");
        return Stamp(attributes.HasFlag(FileAttributes.Directory) ? new DirectoryInfo(full) : new FileInfo(full));
    }

    // Stable while files inside this directory are created, renamed and deleted.
    // Cloud providers can synthesize a different file ID on each open. For those
    // drives verify the resolved path and require a successful listing instead.
    internal static string RootIdentity(string root)
    {
        if (NetworkPaths.Shared.IsNetwork(root)) return "";
        var parts = FileRevision.Read(root).Split('.');
        return parts.Length != 6 ? "" : string.Join(".", parts.Take(4));
    }

    internal static void CheckListing(string root, long included)
    {
        // Directory.Exists also succeeds for a drive with a cached mount point
        // that can no longer enumerate its contents.
        using var files = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
        while (files.MoveNext())
        {
            if (included == 0 || !Leftover(Path.GetFileName(files.Current))) return;
        }
        if (included != 0) throw new IOException($"This folder now appears empty. Check the connection and preview again. {root}");
    }

    internal static string VerifyRoot(string root)
    {
        for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent) RequireDirectory(dir.FullName);
        var native = NativePath.Win32Path(root) ?? throw new InvalidDataException("Invalid sync root.");
        using var handle = CreateFileW(native, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new IOException($"Cannot open the sync root. {root}");
        return (ResolvedPath(handle) ?? root).TrimEnd('\\');
    }

    internal static string? ResolvedPath(SafeFileHandle handle)
    {
        var buffer = System.Buffers.ArrayPool<char>.Shared.Rent(1024);
        try
        {
            var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
            if (length >= buffer.Length && length <= 32768)
            {
                var larger = new char[length + 1];
                length = GetFinalPathNameByHandleW(handle, larger, (uint)larger.Length, 0);
                return length > 0 && length < larger.Length ? new string(larger, 0, (int)length) : null;
            }
            return length > 0 && length < buffer.Length ? new string(buffer, 0, (int)length) : null;
        }
        finally { System.Buffers.ArrayPool<char>.Shared.Return(buffer); }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr attributes, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] buffer, uint size, uint flags);
}
