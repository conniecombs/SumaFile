using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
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
}
