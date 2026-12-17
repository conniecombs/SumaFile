using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

internal static partial class FileRevision
{
    // Grant rename and cleanup rights only to this open writer. In particular,
    // don't share DELETE while a report is still being composed.
    internal static FileStream CreateReport(string path)
    {
        const int buffer = 128 * 1024;
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, buffer, FileOptions.SequentialScan);

        var native = NativePath.Win32Path(path) ?? throw new IOException($"Invalid temporary path. {path}");
        const uint write = 0x40000000, delete = 0x10000, readAttributes = 0x80, createNew = 1, sequential = 0x08000000;
        var handle = CreateFileW(native, write | delete | readAttributes, (uint)FileShare.Read,
            IntPtr.Zero, createNew, sequential, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw FileError("Cannot create the temporary file", path);
            return new FileStream(handle, FileAccess.Write, buffer, isAsync: false);
        }
        catch
        {
            if (!handle.IsInvalid) DiscardReport(handle, path);
            handle.Dispose();
            throw;
        }
    }

    internal static void DiscardReport(SafeFileHandle handle, string path)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) File.Delete(path);
            else if (!handle.IsClosed) DeleteHeld(handle, path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // For a reviewed source, keep its name locked as well as its contents.
    // Never reopen that name to perform the mutation after checking the stamp.
    internal static void DeleteConfirmed(string path, string revision, bool directory = false, SafeFileHandle? held = null)
    {
        using var owned = held is null ? HoldForRename(path, directory, shareDelete: false) : null;
        var handle = held ?? owned;
        RequireHeldName(handle, path, revision);
        if (handle is not null) DeleteHeld(handle, path);
        else if (directory) Directory.Delete(path);
        else File.Delete(path);
    }

    internal static string MoveConfirmed(string path, string destination, string revision, bool directory = false)
    {
        using var handle = HoldForRename(path, directory, shareDelete: false);
        RequireHeldName(handle, path, revision);
        if (handle is null && directory) Directory.Move(path, destination);
        else RenameHeld(handle, path, destination);
        return RequireHeldName(handle, destination);
    }

    // FileDispositionInfo marks the opened file for deletion when closed.
    // Never retry by path. That name might already belong to someone else.
    private static void DeleteHeld(SafeFileHandle handle, string path)
    {
        const int disposition = 4;
        if (!SetFileInformationByHandle(handle, disposition, [1], 1))
            throw FileError("Cannot remove the item", path);
    }

    // FILE_RENAME_INFO includes a pointer-sized field and a variable-length
    // UTF-16 name. Use the runtime's offsets for both 32- and 64-bit Windows.
    [StructLayout(LayoutKind.Sequential)]
    private struct RenameInfo
    {
        public uint Flags;
        public IntPtr RootDirectory;
        public uint FileNameLength;
        public ushort FileName;
    }

    internal static void RenameHeld(SafeFileHandle? handle, string source, string destination, bool overwrite = false)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.Move(source, destination, overwrite);
            return;
        }
        if (handle is null || handle.IsInvalid || handle.IsClosed) throw new IOException($"Cannot rename {source}.");
        var native = NativePath.Win32Path(Path.GetFullPath(destination)) ?? throw new IOException($"Invalid path. {destination}");
        var offset = (int)Marshal.OffsetOf<RenameInfo>(nameof(RenameInfo.FileName));
        var name = MemoryMarshal.AsBytes(native.AsSpan());
        var data = new byte[Math.Max(Marshal.SizeOf<RenameInfo>(), checked(offset + name.Length + sizeof(ushort)))];
        ref var info = ref MemoryMarshal.AsRef<RenameInfo>(data.AsSpan());
        info.Flags = overwrite ? 1u : 0u;
        info.FileNameLength = (uint)name.Length;
        name.CopyTo(data.AsSpan(offset));
        const int rename = 3;
        if (!SetFileInformationByHandle(handle, rename, data, (uint)data.Length))
            throw FileError("Cannot publish the file", destination);
    }

    private static IOException FileError(string action, string path)
    {
        var error = new Win32Exception(Marshal.GetLastWin32Error());
        return new IOException($"{action}. {error.Message} {path}", error);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, byte[] data, uint size);
}
