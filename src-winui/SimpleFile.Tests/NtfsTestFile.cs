using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace SimpleFile.Tests;

// Shared only by the two local test assemblies. Use disposable paths.
internal static class NtfsTestFile
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string path, string existing, IntPtr security);

    internal static void Link(string path, string existing) =>
        Assert.True(CreateHardLinkW(path, existing, IntPtr.Zero));

    internal static void SetDistinctAccess(string source, DirectoryInfo output)
    {
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User!;
        var fileRules = new FileSecurity();
        fileRules.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        fileRules.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(source).SetAccessControl(fileRules);
        var folderRules = new DirectorySecurity();
        folderRules.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        folderRules.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
            InheritanceFlags.ObjectInherit | InheritanceFlags.ContainerInherit, PropagationFlags.None, AccessControlType.Allow));
        output.SetAccessControl(folderRules);
    }

    internal static string OwnerAndAccess(string path)
    {
        const AccessControlSections sections = AccessControlSections.Owner | AccessControlSections.Access;
        return new FileInfo(path).GetAccessControl(sections).GetSecurityDescriptorSddlForm(sections);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetEaFile(SafeFileHandle file, [Out] nuint[] io, byte[] record, uint length);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtQueryEaFile(SafeFileHandle file, [Out] nuint[] io, [Out] byte[] record, uint length,
        byte singleEntry, byte[] names, uint namesLength, nint index, byte restart);

    // A single FILE_FULL_EA_INFORMATION entry. Use binary data longer than
    // the service's initial query buffer, including embedded zero bytes.
    internal static byte[] WriteTestEa(string path, byte seed)
    {
        const int size = 1024;
        var record = new byte[8 + 8 + 1 + size];
        record[5] = 8;
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(6), size);
        "SUMAFILE"u8.CopyTo(record.AsSpan(8));
        new Random(seed).NextBytes(record.AsSpan(17));
        record[18] = 0;
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite);
        Assert.Equal(0, NtSetEaFile(file, new nuint[2], record, (uint)record.Length));
        return record;
    }

    internal static void AssertTestEa(string path, byte[] expected)
    {
        // Ask specifically for the user EA so Windows' own attributes do
        // not affect the result. IO_STATUS_BLOCK contains two native words.
        var names = new byte[5 + 8 + 1];
        names[4] = 8;
        "SUMAFILE"u8.CopyTo(names.AsSpan(5));
        var io = new nuint[2];
        var actual = new byte[expected.Length + 3];
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Assert.Equal(0, NtQueryEaFile(file, io, actual, (uint)actual.Length, 1, names, (uint)names.Length, 0, 1));
        Assert.InRange(io[1], (nuint)expected.Length, (nuint)actual.Length);
        Assert.Equal(expected, actual[..expected.Length]);
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, nint input, uint inputSize,
        nint output, uint outputSize, out uint returned, nint overlapped);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle OpenCompressionTarget(string path, uint access, FileShare share, nint security,
        FileMode mode, uint flags, nint template);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "DeviceIoControl", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetCompression(SafeFileHandle file, uint code, ref ushort format, uint size,
        nint output, uint outputSize, out uint returned, nint overlapped);

    internal static void EnableNtfsCompression(string path)
    {
        const uint genericReadWrite = 0xc0000000, backupSemantics = 0x02000000, setCompression = 0x9c040;
        using (var handle = OpenCompressionTarget(path, genericReadWrite, FileShare.None, 0, FileMode.Open, backupSemantics, 0))
        {
            Assert.False(handle.IsInvalid, $"Open compression target failed with {Marshal.GetLastWin32Error()}");
            ushort format = 1; // COMPRESSION_FORMAT_DEFAULT
            Assert.True(SetCompression(handle, setCompression, ref format, sizeof(ushort), 0, 0, out _, 0),
                $"FSCTL_SET_COMPRESSION failed with {Marshal.GetLastWin32Error()}");
        }
        Assert.True(File.GetAttributes(path).HasFlag(FileAttributes.Compressed));
    }

    internal static void WriteSparseSource(string path, bool emptyRanges)
    {
        const uint setSparse = 0x900C4;
        using var file = File.Open(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        Assert.True(DeviceIoControl(file.SafeFileHandle, setSparse, 0, 0, 0, 0, out _, 0));
        file.SetLength(12 * 1024 * 1024 + 29);
        if (emptyRanges) return;
        file.Write("head"u8);
        file.Position = 4 * 1024 * 1024 - 3;
        file.Write("cross-block"u8);
        file.Position = 9 * 1024 * 1024 + 7;
        file.Write("last extent"u8);
    }

    internal static Action<string> WriteFidelitySource(string source, FileAttributes attributes, bool emptyRanges)
    {
        var sparse = attributes.HasFlag(FileAttributes.SparseFile);
        var compressed = attributes.HasFlag(FileAttributes.Compressed);
        if (sparse) WriteSparseSource(source, emptyRanges);
        else if (compressed)
        {
            // In an already compressed folder NTFS may defer allocation of
            // buffered writes. Flush before measuring the fixture's extents.
            using (var file = File.Open(source, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(System.Text.Encoding.ASCII.GetBytes(new string('K', 2 * 1024 * 1024) + "end"));
                file.Flush(flushToDisk: true);
            }
            if (!File.GetAttributes(source).HasFlag(FileAttributes.Compressed)) EnableNtfsCompression(source);
        }
        else File.WriteAllText(source, "preserve basic NTFS metadata");
        var created = new DateTime(2020, 1, 8, 6, 7, 8, DateTimeKind.Utc).AddTicks(12345);
        var modified = created.AddDays(4).AddTicks(319);
        File.SetCreationTimeUtc(source, created);
        File.SetLastWriteTimeUtc(source, modified);
        File.SetAttributes(source, FileAttributes.Archive | (attributes & ~(FileAttributes.SparseFile | FileAttributes.Compressed)));
        static byte[] Contents(string path)
        {
            using var file = File.OpenRead(path);
            return SHA256.HashData(file);
        }
        var hash = Contents(source);
        void Check(string path)
        {
            const FileAttributes mask = FileAttributes.ReadOnly | FileAttributes.NotContentIndexed |
                FileAttributes.Hidden | FileAttributes.System | FileAttributes.SparseFile | FileAttributes.Compressed;
            Assert.Equal(attributes, File.GetAttributes(path) & mask);
            Assert.Equal(hash, Contents(path));
            Assert.Equal(created, File.GetCreationTimeUtc(path));
            Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
            if (!sparse && !compressed) return;
            if (sparse) Assert.Equal(12 * 1024 * 1024 + 29, new FileInfo(path).Length);
            // Flags alone do not prove that the storage savings survived.
            var low = GetCompressedFileSizeW(path, out var high);
            Assert.Equal(0U, high);
            Assert.True(low < 1024 * 1024, $"Allocated {low} bytes for {attributes}");
        }

        Check(source);
        return Check;
    }
}
