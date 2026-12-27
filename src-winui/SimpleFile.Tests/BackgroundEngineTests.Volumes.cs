using SimpleFile.Core;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    private enum Transfer { Copy, Replace, Move }

    private static async Task QualifyVolumesAsync(string app, string profile, string stage, char drive,
        PilotSession peer, CancellationToken ct)
    {
        using var other = new VolumeFixture(stage, drive);
        var local = Directory.CreateDirectory(Path.Combine(stage, "local")).FullName;
        Assert.NotEqual(FileRevision.Read(local).Split('.')[0], FileRevision.Read(other.Root).Split('.')[0]);
        foreach (var (input, output) in new[] { (local, other.Root), (other.Root, local) })
        {
            using var route = new ExplorerEngineRoute(app, profile, input, output);
            foreach (var kind in Enum.GetValues<Transfer>())
            {
                var file = $"{kind}-{input[0]}-Δ.bin";
                var source = Path.Combine(input, file);
                var target = Path.Combine(output, file);
                var payload = other.Seed(source);
                var old = kind == Transfer.Replace ? other.Seed(target) : null;
                var row = await SubmitAsync(route, source, kind, ct);
                var id = Guid.ParseExact(row.OperationId!, "N");
                var receipt = await LocalCopyPilot.GetReceiptAsync(peer.Client, profile, id, ct);
                Assert.Equal("completed", receipt.Status);
                Assert.Equal(kind == Transfer.Move, receipt.Reason == "verifiedMove");
                Assert.Equal(payload, Fingerprint(target));
                Assert.Equal(kind != Transfer.Move, File.Exists(source));
                await using var view = new PilotDesktopController(app, profile, safeMode: false);
                async Task<PilotCopy> ReadAsync() =>
                    Assert.Single((await view.RefreshAsync(true, ct)).Copies, copy => copy.Id == id);

                var current = await ReadAsync();
                Assert.True(current.UndoEligible, $"Missing Undo for {file}.");
                if (kind == Transfer.Move)
                {
                    // A new occupant of either vacancy must block both renames.
                    var sentinel = other.Seed(source);
                    Assert.False((await ReadAsync()).UndoEligible);
                    Assert.Equal(payload, Fingerprint(target));
                    var sentinelRevision = FileRevision.Read(source);
                    Assert.Equal(sentinel, Fingerprint(source));
                    FileRevision.DeleteConfirmed(source, sentinelRevision);
                    current = await ReadAsync();
                }
                await view.ChangeHistoryAsync(current, ct);
                Assert.Equal(payload, Fingerprint(source));
                if (old is null) Assert.False(File.Exists(target));
                else Assert.Equal(old, Fingerprint(target));
                var undone = await ReadAsync();
                Assert.True(undone.RedoEligible, $"Missing Redo for {file}.");
                await view.ChangeHistoryAsync(undone, ct);
                Assert.Equal(payload, Fingerprint(target));
                Assert.Equal(kind != Transfer.Move, File.Exists(source));
                var again = await ReadAsync();
                Assert.Equal(2, again.History?.Version);
                Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(peer.Client, profile, id, ct));
            }
            await QualifyTreePairAsync(route, profile, peer, other, crossVolume: true, ct);
        }
    }

    private static async Task<TransferOperationViewModel> SubmitAsync(ExplorerEngineRoute route, string source,
        Transfer kind, CancellationToken ct)
    {
        var manager = new TransferManagerViewModel();
        var output = route.Output;
        TransferOperationViewModel[] rows;
        if (kind == Transfer.Move)
        {
            Task<TransferOperationViewModel[]> MoveAsync(bool agree) =>
                route.EnqueueMoveAsync(manager, [source], output, items =>
                {
                    var item = Assert.Single(items);
                    Assert.True(item.Verified);
                    Assert.Equal(source, item.Source);
                    return Task.FromResult(agree);
                });
            Assert.Empty(await MoveAsync(false));
            Assert.True(File.Exists(source));
            rows = await MoveAsync(true);
        }
        else
        {
            rows = await route.EnqueueAsync(manager, [source], output, false, true, null, review =>
            {
                Assert.Equal(Transfer.Replace, kind);
                Assert.True(review.CanReplace);
                review.Replace = true;
                return Task.FromResult(true);
            });
        }
        var row = Assert.Single(rows);
        Assert.True(await row.CompletionTask.WaitAsync(ct) == TransferOperationStatus.Completed,
            $"{source} -> {output}: {row.ErrorMessage}");
        return row;
    }

    private static string Fingerprint(string path)
    {
        using var file = FileRevision.OpenOrdinaryFile(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    // No recursive removal, no drive enumeration or implicit destination.
    // Pin the freshly created directory. Clean only verified test payloads
    // using the exact file revision and reject unexpected files or aliases.
    private sealed class VolumeFixture : IDisposable
    {
        private readonly IDisposable _pin;
        private readonly HashSet<string> _hashes = [];
        private readonly Dictionary<string, string> _directories = new(StringComparer.Ordinal);
        private readonly string _identity;
        internal string Root { get; }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern bool CreateDirectoryW(string path, IntPtr attributes);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool GetVolumeInformationW(string root, nint label, uint length, out uint serial,
            nint maxComponent, nint flags, nint format, uint formatLength);

        internal VolumeFixture(string stage, char? drive = null)
        {
            var key = Guid.ParseExact(Path.GetFileName(stage), "N");
            if (drive is { } letter)
                Assert.True(char.IsAsciiLetterUpper(letter) && letter != char.ToUpperInvariant(stage[0]));
            Root = drive is null ? Path.Combine(stage, "tree-peer") : $@"{drive}:\SumaFile-Test-{key:N}";
            BackgroundTransfers.RequireVolume(Root, selectedData: true);
            if (drive is not null && Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_VOLUME_SERIAL") is { } expected)
            {
                Assert.True(GetVolumeInformationW(Root[..3], 0, 0, out var serial, 0, 0, 0, 0));
                Assert.Equal(expected, serial.ToString("X8"));
            }
            Assert.True(CreateDirectoryW(Root, IntPtr.Zero), "Cannot create a unique test directory.");
            _pin = FileRevision.HoldCopyFolder(Root);
            _identity = LocalCopyScope.Identity(Path.Combine(Root, "item"));
        }

        internal string Create(string parent, string leaf)
        {
            Assert.Equal(Path.GetFileName(leaf), leaf);
            var path = Path.Combine(parent, leaf);
            Assert.True(CreateDirectoryW(path, IntPtr.Zero), "A test folder already exists.");
            Track(path, FileRevision.Read(path));
            return path;
        }

        internal void Track(string path, string revision)
        {
            Assert.True(FileRevision.SameFolder(path, revision));
            if (path.StartsWith(Root + "\\", StringComparison.Ordinal))
                _directories.Add(path, revision);
        }

        internal string Seed(string path)
        {
            var data = RandomNumberGenerator.GetBytes(256 * 1024 + 31);
            var hash = Convert.ToHexString(SHA256.HashData(data));
            _hashes.Add(hash);
            using var file = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(data);
            file.Flush(flushToDisk: true);
            return hash;
        }

        private void CleanFiles(string directory)
        {
            foreach (var file in Directory.EnumerateFileSystemEntries(directory))
            {
                Assert.Equal(directory, Path.GetDirectoryName(file));
                var stamp = FileRevision.Read(file);
                Assert.Contains(Fingerprint(file), _hashes);
                FileRevision.DeleteConfirmed(file, stamp);
            }
        }

        public void Dispose()
        {
            string revision;
            try
            {
                Assert.Equal(_identity, LocalCopyScope.Identity(Path.Combine(Root, "item")));
                // Only exclusive test creations and folders proven by receipts
                // qualify. Check every ancestor before removing any contents.
                using var parents = new ListOfPins();
                foreach (var pair in _directories.OrderBy(pair => pair.Key.Length))
                    parents.Add(pair.Key, pair.Value);
                foreach (var path in _directories.Keys.OrderByDescending(path => path.Length))
                {
                    CleanFiles(path);
                    var current = FileRevision.Read(path);
                    parents.Release(path);
                    FileRevision.DeleteConfirmed(path, current, directory: true);
                }
                CleanFiles(Root);
                revision = FileRevision.Read(Root);
            }
            finally { _pin.Dispose(); }
            FileRevision.DeleteConfirmed(Root, revision, directory: true);
            Assert.False(Directory.Exists(Root));
        }

        private sealed class ListOfPins : IDisposable
        {
            private readonly Dictionary<string, IDisposable> _pins = [];

            internal void Add(string path, string revision)
            {
                _pins.Add(path, FileRevision.HoldCopyFolder(path, exactLeaf: true));
                Assert.True(FileRevision.SameFolder(path, revision));
            }

            internal void Release(string path)
            {
                _pins[path].Dispose();
                _pins.Remove(path);
            }

            public void Dispose()
            {
                foreach (var pin in _pins.Values) pin.Dispose();
            }
        }
    }
}
