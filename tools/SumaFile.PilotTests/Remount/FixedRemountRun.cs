using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

// Only the controller may attach or detach images. All markers and profiles
// stay on the local volume. No path from a marker is ever used for file I/O.
internal sealed class FixedRemountRun
{
    private readonly string _run, _leaf, _imageRoot;
    private readonly char _letter;
    internal string Stage { get; }

    internal FixedRemountRun()
    {
        _run = Environment.GetEnvironmentVariable("SUMAFILE_TEST_FIXED_RUN")
            ?? throw new InvalidDataException("Missing local run directory.");
        _leaf = Path.GetFileName(_run);
        var drive = Environment.GetEnvironmentVariable("SUMAFILE_PILOT_MOVE_DRIVE");
        if (!Path.IsPathFullyQualified(_run) || _run != Path.GetFullPath(_run) ||
            !char.IsAsciiLetterUpper(_run[0]) || !_leaf.StartsWith("run-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(_leaf[4..], "N", out var id) || _leaf != $"run-{id:N}" ||
            drive is not { Length: 1 } || !char.IsAsciiLetterUpper(drive[0]) || drive[0] == _run[0] ||
            Environment.GetEnvironmentVariable("SUMAFILE_PILOT_MAINTENANCE_DRIVES") is not null)
            throw new InvalidDataException("Expected a private run, one other drive and no maintenance overrides.");
        PilotInventory.CheckDirectory(_run);
        _letter = drive[0];
        _imageRoot = _letter + _run[1..];
        // The run is already unique. Leave space for SQLite journal names.
        Stage = Path.Combine(_run, "cases");
        CreateExclusive(Stage);
    }

    internal string Output(string workspace)
    {
        if (!workspace.StartsWith(Stage + "\\", StringComparison.Ordinal))
            throw new InvalidDataException("The profile does not belong to this run.");
        return Path.Combine(_letter + workspace[1..], "output");
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern bool CreateDirectoryW(string name, IntPtr security);

    private static void CreateExclusive(string path)
    {
        if (!CreateDirectoryW(path, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot create fresh test folder {path}.");
    }

    // Each fresh image starts empty. Create each component exclusively
    // and pin it before descending. The owner discards both whole images.
    internal sealed class Image : IDisposable
    {
        private readonly Stack<IDisposable> _pins = new();
        internal string Revision { get; }

        internal Image(string root, string? returning)
        {
            var disk = new DriveInfo(root);
            if (disk.DriveType != DriveType.Fixed || disk.DriveFormat != "NTFS")
                throw new InvalidDataException("Expected a fixed NTFS test image.");
            try
            {
                foreach (var path in PilotInventory.Ancestors(root))
                {
                    if (returning is null) CreateExclusive(path);
                    _pins.Push(FileRevision.HoldCopyFolder(path, exactLeaf: true));
                }
                Revision = FileRevision.Read(root);
                Assert.NotEmpty(Revision);
                if (returning is not null) Assert.True(FileRevision.SameFolder(root, returning));
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            while (_pins.TryPop(out var pin)) pin.Dispose();
        }
    }

    internal Image PinImage(string? returning = null) => new(_imageRoot, returning);

    internal void CheckAbsent() => Assert.DoesNotContain($"{_letter}:\\", Environment.GetLogicalDrives());

    internal async Task ExchangeAsync(string signal, string expected, CancellationToken ct)
    {
        var next = Path.Combine(_run, expected);
        Assert.False(File.Exists(next));
        var marker = Path.Combine(_run, signal);
        using (var output = new FileStream(marker + ".tmp", FileMode.CreateNew, FileAccess.Write, FileShare.None))
            output.Write(Encoding.UTF8.GetBytes(_leaf));
        File.Move(marker + ".tmp", marker);
        while (!File.Exists(next))
        {
            if (File.Exists(Path.Combine(_run, "failed")))
                throw new IOException($"The test image helper failed before {expected}.");
            await Task.Delay(100, ct);
        }
        Assert.Equal(_leaf, await File.ReadAllTextAsync(next, ct));
    }
}
