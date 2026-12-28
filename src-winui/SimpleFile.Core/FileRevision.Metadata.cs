using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

internal static partial class FileRevision
{
    private const int FileBasicInfo = 0;

    internal static bool IsPlainInventoryFile(SafeFileHandle handle) =>
        GetFileInformationByHandle(handle, out var info) && info.Links == 1
        && ((FileAttributes)info.Attributes & (FileAttributes.Directory | FileAttributes.Device |
            FileAttributes.Offline | FileAttributes.ReparsePoint)) == 0
        && HasSingleDataStream(handle);

    // FILE_STREAM_INFO. A single unnamed stream fits in this buffer.
    // Reject a named stream, a linked second entry or incomplete data.
    internal static bool HasSingleDataStream(SafeFileHandle handle)
    {
        const int fileStreamInfo = 7;
        var stream = new byte[64];
        return ReadStreams(handle, fileStreamInfo, stream, (uint)stream.Length)
            && BitConverter.ToUInt32(stream, 0) == 0 && BitConverter.ToUInt32(stream, 4) == 14
            && System.Text.Encoding.Unicode.GetString(stream, 24, 14) == "::$DATA";
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx")]
    private static extern bool ReadStreams(SafeFileHandle handle, int kind, [Out] byte[] data, uint length);

    internal static MetadataSource ReadMetadata(string path)
    {
        using var handle = OpenMetadata(path, write: false);
        return ReadMetadata(handle, path);
    }

    private static SafeFileHandle OpenMetadata(string path, bool write)
    {
        TransferArtifacts.RequireOrdinaryPath(path);
        var native = NativePath.Win32Path(path) ?? throw new IOException($"Invalid path. {path}");
        const uint readAttributes = 0x80, writeAttributes = 0x100, openExisting = 3;
        const uint openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
        var handle = CreateFileW(native, write ? readAttributes | writeAttributes : readAttributes, write ? 1u : 7u,
            IntPtr.Zero, openExisting, openReparsePoint | backupSemantics, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        var error = MetadataError(path);
        handle.Dispose();
        throw error;
    }

    private static MetadataSource ReadMetadata(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw MetadataError(path);
        var attributes = (FileAttributes)info.Attributes;
        var folder = (attributes & FileAttributes.Directory) != 0;
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device)) != 0 ||
            (!folder && info.Links > 1))
            throw new IOException($"Links, shared hard links, devices and offline items cannot be edited. {path}");
        var revision = Read(handle, info);
        if (revision.Length == 0) throw new IOException($"Cannot identify this item. {path}");
        return new(path, new(DateTime.FromFileTimeUtc((long)info.Created), DateTime.FromFileTimeUtc((long)info.Modified),
            attributes & MetadataValues.Editable), revision, folder);
    }

    // Validate and edit the opened item. Never issue a second path-based write after the checks.
    internal static string ChangeMetadata(string path, string expectedRevision, MetadataValues expected, MetadataValues desired)
    {
        using var handle = OpenMetadata(path, write: true);
        var current = ReadMetadata(handle, path);
        if (current.Revision != expectedRevision || current.Before != expected)
            throw new IOException($"This item has changed. Review it again. {path}");
        Write(handle, path, expected, desired);
        try
        {
            var after = ReadMetadata(handle, path);
            if (after.Before != desired)
                throw new IOException($"The file system could not store the requested times or attributes exactly. {path}");
            return after.Revision;
        }
        catch (Exception failure)
        {
            try
            {
                Write(handle, path, desired, expected);
                if (ReadMetadata(handle, path).Before != expected)
                    throw new IOException("The original values could not be verified.");
            }
            catch (Exception rollback)
            {
                throw new IOException($"Check the dates and attributes on {path}. Restoration failed. {rollback.Message}", failure);
            }
            throw;
        }
    }

    private static void Write(SafeFileHandle handle, string path, MetadataValues from, MetadataValues to)
    {
        var basic = new BasicInfo();
        if (to.CreatedUtc != from.CreatedUtc) basic.Created = to.CreatedUtc.ToFileTimeUtc();
        if (to.ModifiedUtc != from.ModifiedUtc) basic.Written = to.ModifiedUtc.ToFileTimeUtc();
        if (to.Flags != from.Flags)
        {
            if (!GetFileInformationByHandle(handle, out var info)) throw MetadataError(path);
            var other = (FileAttributes)info.Attributes & ~(MetadataValues.Editable | FileAttributes.Normal);
            basic.Attributes = (uint)(other | to.Flags);
            if (basic.Attributes == 0) basic.Attributes = (uint)FileAttributes.Normal;
        }
        if (!SetFileInformationByHandle(handle, FileBasicInfo, in basic, (uint)Marshal.SizeOf<BasicInfo>()))
            throw MetadataError(path);
    }

    private static IOException MetadataError(string path)
    {
        var error = new Win32Exception(Marshal.GetLastWin32Error());
        return new IOException($"Unable to access dates or attributes. {path} · {error.Message}", error);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, in BasicInfo data, uint size);
}
