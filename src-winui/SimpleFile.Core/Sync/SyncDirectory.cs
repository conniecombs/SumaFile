using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace SimpleFile.Core;

// Windows lists the file's change time alongside its name, size and write time.
// Keep that additional observation for local files without opening each one.
// A mapped provider can synthesize different times at enumeration and open.
internal static class SyncDirectory
{
    internal readonly record struct Entry(string Name, FileAttributes Attributes, long Created,
        long Modified, long Size, long Changed, FileSystemInfo? Managed = null)
    {
        internal SyncStamp Stamp(string folder)
        {
            if (Managed is not null) return SyncPaths.Stamp(Managed);
            var directory = (Attributes & FileAttributes.Directory) != 0;
            if ((Attributes & FileAttributes.ReparsePoint) != 0)
            {
                var path = Path.Combine(folder, Name);
                return SyncPaths.Stamp(directory ? new DirectoryInfo(path) : new FileInfo(path));
            }
            try
            {
                var created = DateTime.FromFileTimeUtc(Created).Ticks;
                return directory ? new(SyncEntryKind.Directory, 0, 0, created)
                    : new(SyncEntryKind.File, Size, DateTime.FromFileTimeUtc(Modified).Ticks, created);
            }
            catch (ArgumentOutOfRangeException e) { throw new IOException($"Invalid file time for {Name}.", e); }
        }
    }

    private const int BufferSize = 64 * 1024;
    private const int FileFullDirectoryInfo = 14;
    private const int NoMoreFiles = 18;
    private const int NameOffset = 68; // offsetof(FILE_FULL_DIR_INFO, FileName)
    private static readonly EnumerationOptions Options = new()
        { AttributesToSkip = 0, IgnoreInaccessible = false, BufferSize = BufferSize };

    internal static IEnumerable<Entry> Read(string folder, bool local)
    {
        if (local && OperatingSystem.IsWindows() && NativePath.Win32Path(folder) is { } path)
        {
            // FILE_LIST_DIRECTORY, share read/write/delete, open existing,
            // directory semantics and no traversal of a replacement junction.
            using var handle = CreateFileW(path, 1, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (!handle.IsInvalid)
            {
                var bytes = ArrayPool<byte>.Shared.Rent(BufferSize);
                try
                {
                    var first = true;
                    while (true)
                    {
                        if (!ReadDirectory(handle, FileFullDirectoryInfo, bytes, BufferSize))
                        {
                            var error = Marshal.GetLastPInvokeError();
                            if (error == NoMoreFiles) yield break;
                            // Older providers may reject this information class.
                            // Never restart a partially read directory.
                            if (first && error is 1 or 50 or 87 or 120) break;
                            throw new IOException($"Cannot read {folder}. {new Win32Exception(error).Message}");
                        }
                        first = false;
                        for (var position = 0; ;)
                        {
                            var item = Decode(bytes, position, out var next);
                            if (item.Name is not ("." or "..")) yield return item;
                            if (next == 0) break;
                            position += next;
                        }
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(bytes); }
            }
        }
        SyncPaths.RequireDirectory(folder);
        foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", Options))
            yield return new(item.Name, item.Attributes, 0, 0, 0, 0, item);
    }

    private static Entry Decode(byte[] bytes, int offset, out int next)
    {
        // FILE_FULL_DIR_INFO records are linked by byte offsets with a
        // length-delimited UTF-16 name. Reject malformed/truncated records.
        var remaining = BufferSize - offset;
        if (remaining < NameOffset) throw new IOException("Incomplete Windows folder listing.");
        next = BitConverter.ToInt32(bytes, offset);
        var length = BitConverter.ToInt32(bytes, offset + 60);
        if (next < 0 || next > remaining - NameOffset || length <= 0 || length % 2 != 0
            || length > (next == 0 ? remaining : next) - NameOffset)
            throw new IOException("Invalid Windows folder listing.");
        var name = new string(MemoryMarshal.Cast<byte, char>(bytes.AsSpan(offset + NameOffset, length)));
        return new(name, (FileAttributes)BitConverter.ToInt32(bytes, offset + 56),
            BitConverter.ToInt64(bytes, offset + 8), BitConverter.ToInt64(bytes, offset + 24),
            BitConverter.ToInt64(bytes, offset + 40), BitConverter.ToInt64(bytes, offset + 32));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    private static extern bool ReadDirectory(SafeFileHandle handle, int kind, [Out] byte[] data, uint size);
}
