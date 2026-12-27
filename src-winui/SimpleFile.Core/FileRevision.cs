using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

/// <summary>
/// Matches sumafile_transfer::staging::undo_revision. One metadata-only handle binds
/// the identity, length and times to the same entry without following a final link.
/// An empty stamp is an explicit refusal to act on a file we cannot identify.
/// </summary>
internal static partial class FileRevision
{
    // Same BY_HANDLE_FILE_INFORMATION fields as InstallationGate.nsh and
    // writer_mode.rs. A short name or directory alias must join the same gate.
    internal static string InstallationKey(string directory)
    {
        var path = NativePath.Win32Path(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)))
            ?? throw new IOException("Cannot identify the SumaFile installation path.");
        using var handle = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)
            || (info.IndexHigh | info.IndexLow) == 0)
            throw new IOException("Cannot identify the SumaFile installation folder.");
        return $@"Global\SumaFile.Install.v1.{info.VolumeSerial:X8}.{info.IndexHigh:X8}.{info.IndexLow:X8}";
    }

    internal static string Read(string path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                FileSystemInfo entry = Directory.Exists(path) ? new DirectoryInfo(path) : new FileInfo(path);
                if (!entry.Exists) return "";
                return $"{(entry is FileInfo file ? file.Length : 0):x}.{entry.CreationTimeUtc.Ticks:x}.{entry.LastWriteTimeUtc.Ticks:x}";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return ""; }
        }

        if (NativePath.Win32Path(path) is not { } native) return "";
        using var handle = CreateFileW(native, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return "";
        return Read(handle, info);
    }

    // Volume and file ID come from the open writer, before another file can
    // claim the published name. A path that changes identity cannot be undone.
    internal static string ReadIdentity(FileStream writer)
    {
        if (!OperatingSystem.IsWindows() || !GetFileInformationByHandle(writer.SafeFileHandle, out var info)) return "";
        var stamp = Read(writer.SafeFileHandle, info);
        if (stamp.Length == 0) return "";
        return stamp[..(stamp.IndexOf('.', stamp.IndexOf('.') + 1) + 1)];
    }

    private static string Read(SafeFileHandle handle, HandleInfo info)
    {
        ulong volume = info.VolumeSerial;
        UInt128 number = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        if (ReadId(handle, 18, out var id, (uint)Marshal.SizeOf<IdInfo>()) && (id.High | id.Low) != 0)
        {
            volume = id.Volume;
            number = ((UInt128)id.High << 64) | id.Low;
        }
        else if (number == 0 || number == ulong.MaxValue) return "";
        var length = (info.Attributes & 16) != 0 ? 0 : ((ulong)info.LengthHigh << 32) | info.LengthLow;
        var changed = ReadBasic(handle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>()) ? basic.Changed : 0;
        return $"{volume:x}.{number:x}.{length:x}.{info.Created:x}.{info.Modified:x}.{changed:x}";
    }

    // Open the final entry itself. Rechecking its attributes on this handle
    // avoids following a file replaced by a reparse point after enumeration.
    internal static FileStream OpenOrdinaryFile(string path, bool allowRename = false) =>
        OpenOrdinaryFile(path, FileShare.Read | (allowRename ? FileShare.Delete : 0));

    // A viewer must allow log writers and rotation. It checks for changes
    // through the open handle and never uses this sharing mode for a copy.
    internal static FileStream OpenForViewing(string path) =>
        OpenOrdinaryFile(path, FileShare.ReadWrite | FileShare.Delete);

    internal static FileStream PinBrowserDatabase(string path) => OpenOrdinaryFile(path, FileShare.ReadWrite);

    internal static string ViewerVersion(FileStream file) =>
        OperatingSystem.IsWindows() && GetFileInformationByHandle(file.SafeFileHandle, out var info)
            ? Read(file.SafeFileHandle, info) : OperatingSystem.IsWindows() ? "" : Read(file.Name);

    private static FileStream OpenOrdinaryFile(string path, FileShare share)
    {
        if (!OperatingSystem.IsWindows())
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                throw new IOException($"Expected a regular file. {path}");
            return new(path, FileMode.Open, FileAccess.Read, share, 1, FileOptions.SequentialScan);
        }
        var native = NativePath.Win32Path(path) ?? throw new IOException($"Invalid file path. {path}");
        const uint read = 0x80000000, openExisting = 3, openReparsePoint = 0x00200000, sequential = 0x08000000;
        var handle = CreateFileW(native, read, (uint)share, IntPtr.Zero, openExisting,
            openReparsePoint | sequential, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            {
                var error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                throw new IOException($"Cannot read {path}. {error.Message}", error);
            }
            if (((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException($"Expected a regular file. {path}");
            return new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: false);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    // Request rename access before touching the old destination. Holding it
    // through publication prevents a new reader from denying delete sharing
    // or a writer from altering the stage between the two revision checks.
    internal static SafeFileHandle? HoldForRename(string path, bool directory = false, bool shareDelete = true)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var native = NativePath.Win32Path(path) ?? throw new IOException($"Invalid path. {path}");
        const uint deleteAccess = 0x10000, readAttributes = 0x80, openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var flags = openReparsePoint | (directory ? backupSemantics : 0U);
        var share = FileShare.Read | (shareDelete ? FileShare.Delete : 0);
        var handle = CreateFileW(native, deleteAccess | readAttributes, (uint)share, IntPtr.Zero, openExisting, flags, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        handle.Dispose();
        throw new IOException($"Cannot lock this item for a move or removal. {error.Message} {path}", error);
    }

    // The name can be taken by another file while our handle allows rename.
    // Compare the current entry with that same handle after the move. Rename
    // itself may update the change time, so a pre-move stamp is insufficient.
    internal static string RequireHeldName(SafeFileHandle? held, string path, string? expected = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (expected is not null) Require(path, expected);
            return expected ?? Read(path);
        }
        if (held is null || held.IsInvalid || !GetFileInformationByHandle(held, out var info)
            || Read(held, info) is not { Length: > 0 } revision
            || expected is not null && expected != revision || Read(path) != revision)
            throw new IOException($"The file at {path} changed during publication. Check both folders and compare again.");
        return revision;
    }

    // A writer using a chosen directory must not follow a replacement
    // junction or switch to another directory midway through publication.
    internal static SafeFileHandle? HoldFolder(string path, string revision)
    {
        SyncPaths.RequireDirectory(path);
        if (!OperatingSystem.IsWindows()) return null;
        var native = NativePath.Win32Path(path) ?? throw new IOException($"Invalid folder. {path}");
        const uint readAttributes = 0x80, shareReadWrite = 3, openExisting = 3, directorySelf = 0x02200000;
        var handle = CreateFileW(native, readAttributes, shareReadWrite, IntPtr.Zero, openExisting, directorySelf, IntPtr.Zero);
        if (!handle.IsInvalid && GetFileInformationByHandle(handle, out var info)
            && ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory
            && revision.Length != 0 && Read(handle, info) == Read(path) && SameFolder(path, revision)) return handle;
        handle.Dispose();
        throw new IOException($"The destination folder changed or cannot be held open. Review it again. {path}");
    }

    internal static long ChangeTime(string path)
    {
        if (!OperatingSystem.IsWindows() || NativePath.Win32Path(path) is not { } native) return 0;
        using var handle = CreateFileW(native, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        return !handle.IsInvalid && ReadBasic(handle, 0, out var basic, (uint)Marshal.SizeOf<BasicInfo>())
            ? basic.Changed : 0;
    }

    /// <summary>A created folder can have been used and emptied after creation. Check
    /// its stable identity and its contents separately so Undo never collects later additions.</summary>
    internal static bool SameFolder(string path, string revision)
    {
        var current = Read(path);
        if (current.Length == 0 || revision.Length == 0) return false;
        if (current == revision) return true;
        var expectedParts = revision.Split('.');
        var currentParts = current.Split('.');
        return expectedParts.Length == 6 && currentParts.Length == 6 &&
            expectedParts.Take(4).SequenceEqual(currentParts.Take(4));
    }

    internal static void RequireEmptyFolder(string path, string revision)
    {
        if (!SameFolder(path, revision))
            throw new IOException($"Left {path} in place. The folder changed or could no longer be identified.");
        var attrs = File.GetAttributes(path);
        if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != FileAttributes.Directory
            || Directory.EnumerateFileSystemEntries(path).Any())
            throw new IOException($"Left {path} in place. Only an empty, unchanged folder can be removed.");
    }

    public static void Require(string path, string revision)
    {
        if (revision.Length == 0 || !string.Equals(revision, Read(path), StringComparison.Ordinal))
            throw new IOException($"Left {path} in place. It changed, was replaced, or could no longer be identified. Review it before continuing.");
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct HandleInfo
    {
        public uint Attributes;
        public ulong Created, Accessed, Modified;
        public uint VolumeSerial, LengthHigh, LengthLow, Links, IndexHigh, IndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IdInfo { public ulong Volume, Low, High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo { public long Created, Accessed, Written, Changed; public uint Attributes; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out HandleInfo info);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadId(SafeFileHandle handle, int kind, out IdInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadBasic(SafeFileHandle handle, int kind, out BasicInfo info, uint size);
}
