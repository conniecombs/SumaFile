# Hold the folder against renames. The VHD driver may need exclusive data
# access, so retain its file ID and compare each fresh open with the original.
if (-not ('SumaFile.TestDiskGuard' -as [type])) {
    Add-Type -Namespace SumaFile -Name TestDiskGuard -MemberDefinition @'
[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
public static extern bool CreateDirectoryW(string path, IntPtr security);

[DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(
    string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

[StructLayout(LayoutKind.Sequential, Pack = 4)]
private struct Info {
    internal uint Attributes;
    internal ulong Created, Accessed, Modified;
    internal uint Volume, SizeHigh, SizeLow, Links;
    internal ulong Index;
}

[DllImport("kernel32.dll", SetLastError = true)]
private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out Info info);

[DllImport("kernel32.dll", SetLastError = true)]
private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
    int kind, ref int value, uint size);

private static Info Inspect(Microsoft.Win32.SafeHandles.SafeFileHandle file, bool directory)
{
    Info info;
    if (!GetFileInformationByHandle(file, out info))
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    if ((info.Attributes & 0x410) != (directory ? 0x10 : 0) ||
        (!directory && (info.Links != 1 || info.Index == 0)))
        throw new System.IO.IOException("Expected a plain, unaliased test path.");
    return info;
}

public static Microsoft.Win32.SafeHandles.SafeFileHandle Pin(string path, bool directory, bool delete)
{
    const uint listAndReadAttributes = 0x81, deleteAndReadAttributes = 0x10080;
    const uint openExisting = 3, openReparsePoint = 0x00200000, backupSemantics = 0x02000000;
    uint access = directory ? listAndReadAttributes : 0u;
    if (delete) access |= deleteAndReadAttributes;
    var handle = CreateFileW(path, access, directory ? 3u : delete ? 0u : 7u, IntPtr.Zero, openExisting,
        openReparsePoint | backupSemantics, IntPtr.Zero);
    if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    try {
        Inspect(handle, directory);
        return handle;
    } catch {
        handle.Dispose();
        throw;
    }
}

// Query the format-time Dev Drive flag, independent of the volume's current
// trust or antivirus policy. A failed query cannot prove ordinary ReFS.
[StructLayout(LayoutKind.Sequential)]
private struct VolumeState {
    internal uint Flags, Mask, Version, Reserved;
}

[DllImport("kernel32.dll", SetLastError = true)]
private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
    uint code, ref VolumeState input, uint inputBytes, out VolumeState output, uint outputBytes,
    out uint returned, IntPtr overlapped);

public static bool IsDevDrive(string root)
{
    const uint queryPersistentVolumeState = 0x0009023c, devVolume = 0x00002000;
    // This control code targets a filesystem directory handle. Opening the
    // raw volume device instead bypasses the filesystem query.
    const uint readAttributes = 0x80, backupSemantics = 0x02000000;
    using (var file = CreateFileW(root, readAttributes, 7, IntPtr.Zero, 3, backupSemantics, IntPtr.Zero)) {
        if (file.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var input = new VolumeState { Mask = devVolume, Version = 1 };
        uint size = (uint)Marshal.SizeOf<VolumeState>();
        VolumeState result;
        uint returned;
        if (!DeviceIoControl(file, queryPersistentVolumeState, ref input, size, out result, size,
                             out returned, IntPtr.Zero))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        if (returned != size) throw new System.IO.IOException("Incomplete volume state.");
        return (result.Flags & devVolume) != 0;
    }
}

// Windows refuses disposition of a nonempty directory. The deletion request
// applies to the held object, never to a path reopened after a drive swap.
public static void RemoveEmptyFolder(Microsoft.Win32.SafeHandles.SafeFileHandle folder)
{
    Inspect(folder, true);
    int discard = 1;
    if (!SetFileInformationByHandle(folder, 4, ref discard, sizeof(int)))
        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
}

public static void CheckImage(string path, Microsoft.Win32.SafeHandles.SafeFileHandle original, bool remove)
{
    var expected = Inspect(original, false);
    using (var current = Pin(path, false, remove)) {
        var actual = Inspect(current, false);
        if (expected.Volume != actual.Volume || expected.Index != actual.Index)
            throw new System.IO.IOException("The test image changed.");
        // Mark only the checked file for deletion. Never reopen the name to remove it.
        const int fileDispositionInfo = 4;
        int discard = 1;
        if (remove && !SetFileInformationByHandle(current, fileDispositionInfo, ref discard, sizeof(int)))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }
}
'@
}

function Assert-ReFSMode([string]$VolumeId, [bool]$DevDrive) {
    if ([SumaFile.TestDiskGuard]::IsDevDrive($VolumeId) -ne $DevDrive) {
        throw 'The ReFS volume does not match the requested Dev Drive mode.'
    }
}
