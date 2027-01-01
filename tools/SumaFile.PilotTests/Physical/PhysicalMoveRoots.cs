using System.ComponentModel;
using System.Runtime.InteropServices;
using SimpleFile.Core;

namespace SimpleFile.Tests;

// Only built for scripts/test-physical-moves.ps1. The script checks disk
// topology. Each case owns two fresh directories and accepts no caller path.
internal sealed class PhysicalMoveRoots : IDisposable
{
    private sealed class OwnedDirectory : IDisposable
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern bool CreateDirectoryW(string name, IntPtr security);

        internal string Root { get; }
        internal string Revision { get; }
        private readonly IDisposable _pin;

        internal OwnedDirectory(string drive, Guid run)
        {
            Root = Path.Combine(drive, $"SumaFile-VolumeTest-{run:N}");
            if (!CreateDirectoryW(Root, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot create fresh test directory {Root}.");
            _pin = FileRevision.HoldCopyFolder(Root, exactLeaf: true);
            Revision = FileRevision.Read(Root);
        }

        public void Dispose()
        {
            try
            {
                // Hold the root while removing only the test descendants.
                // Never descend through a reparse point or adopt a new root.
                if (!FileRevision.SameFolder(Root, Revision))
                    throw new IOException($"Test directory changed. Inspect {Root}.");
                RemoveChildren(Root);
            }
            finally { _pin.Dispose(); }
            if (!FileRevision.SameFolder(Root, Revision))
                throw new IOException($"Cannot identify the empty test directory {Root}.");
            Directory.Delete(Root, recursive: false);
        }

        private static void RemoveChildren(string root)
        {
            foreach (var item in new DirectoryInfo(root).EnumerateFileSystemInfos())
            {
                if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException($"Unexpected link in {root}.");
                if (item is DirectoryInfo directory)
                {
                    using (FileRevision.HoldCopyFolder(directory.FullName, exactLeaf: true))
                        RemoveChildren(directory.FullName);
                    directory.Delete(recursive: false);
                }
                else item.Delete();
            }
        }
    }

    private readonly OwnedDirectory _from, _to;
    internal string Source => _from.Root;
    internal string Output(string workspace)
    {
        if (!workspace.StartsWith(Source + "\\", StringComparison.Ordinal))
            throw new InvalidDataException("Expected this test's workspace.");
        return Path.Combine(_to.Root + workspace[Source.Length..], "output");
    }

    internal PhysicalMoveRoots()
    {
        var from = Drive("SUMAFILE_TEST_FROM_DRIVE");
        var to = Drive("SUMAFILE_PILOT_MOVE_DRIVE");
        if (from == to) throw new InvalidDataException("Two distinct drives are required.");
        var run = Guid.NewGuid();
        _from = new OwnedDirectory(from, run);
        try
        {
            _to = new OwnedDirectory(to, run);
            if (_from.Revision.Split('.')[0] == _to.Revision.Split('.')[0])
            {
                _to.Dispose();
                throw new InvalidDataException("The two volumes must have distinct NTFS identities.");
            }
        }
        catch { _from.Dispose(); throw; }
    }

    private static string Drive(string variable)
    {
        var letter = Environment.GetEnvironmentVariable(variable);
        if (letter is not { Length: 1 } || !char.IsAsciiLetterUpper(letter[0]))
            throw new InvalidDataException("Select an explicit drive letter.");
        var drive = new DriveInfo(letter);
        if (drive.DriveType != DriveType.Fixed || drive.DriveFormat != "NTFS")
            throw new InvalidDataException("Physical move tests require local fixed NTFS volumes.");
        return drive.Name;
    }

    public void Dispose()
    {
        try { _to.Dispose(); }
        finally { _from.Dispose(); }
    }
}
