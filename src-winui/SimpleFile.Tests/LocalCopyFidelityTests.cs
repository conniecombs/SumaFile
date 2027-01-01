using System.Runtime.InteropServices;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

// Only the compression cases depend on a compression-capable NTFS volume.
// Keep unsupported volumes visible in the test report as skipped cases.
public sealed class LocalCopyCompressionTheoryAttribute : TheoryAttribute
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string root, nint label, uint labelLength, nint serial,
        nint componentLength, out uint flags, nint fileSystem, uint fileSystemLength);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceW(string root, out uint sectorsPerCluster, out uint bytesPerSector,
        out uint freeClusters, out uint totalClusters);

    public LocalCopyCompressionTheoryAttribute()
    {
        if (string.IsNullOrEmpty(LocalCopyServiceTheoryAttribute.Service))
        {
            Skip = "Set SUMAFILE_COPY_TEST_SERVICE to the local-copy-pilot service build.";
            return;
        }
        const uint fileFileCompression = 0x10;
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        if ((GetVolumeInformationW(root, 0, 0, 0, 0, out var flags, 0, 0) && (flags & fileFileCompression) == 0) ||
            (GetDiskFreeSpaceW(root, out var sectors, out var bytes, out _, out _) && (ulong)sectors * bytes > 4096))
            Skip = "Requires a temporary NTFS volume with file compression support.";
    }
}

public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData(false, FileAttributes.ReadOnly, false)]
    [InlineData(true, FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed, false)]
    [InlineData(false, FileAttributes.SparseFile, true)]
    [InlineData(true, FileAttributes.SparseFile | FileAttributes.ReadOnly | FileAttributes.Hidden, false)]
    public Task EngineFileFidelitySurvivesHistoryAndRestart(bool nested, FileAttributes attributes, bool emptyRanges) =>
        CheckFileFidelityAsync(nested, attributes, emptyRanges, compressedFolder: false);

    [LocalCopyCompressionTheory]
    [InlineData(false, FileAttributes.Compressed)]
    [InlineData(true, FileAttributes.Compressed | FileAttributes.ReadOnly)]
    [InlineData(true, (FileAttributes)0)]
    [InlineData(true, FileAttributes.SparseFile)]
    public Task EngineFileFidelityHandlesNtfsCompression(bool compressedFolder, FileAttributes attributes) =>
        CheckFileFidelityAsync(true, attributes, false, compressedFolder);

    private static async Task CheckFileFidelityAsync(bool nested, FileAttributes attributes, bool emptyRanges, bool compressedFolder)
    {
        var f = new ProfileFixture();
        const string name = "Résumé-東京-🌿.bin";
        var source = f.Input(nested ? Path.Combine("photos", name) : name);
        var target = f.Output(nested ? Path.Combine("albums", name) : name);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        if (compressedFolder) NtfsTestFile.EnableNtfsCompression(Path.GetDirectoryName(target)!);
        var check = NtfsTestFile.WriteFidelitySource(source, attributes, emptyRanges);
        var id = LocalCopyPilot.ReserveShared(f.Profile, source, target);
        var kept = Path.Combine(f.Profile, $"undo-{id:N}.kept");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.Equal("completed", receipt.Status);
            check(target);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.Equal("undone", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct)).State);
            Assert.False(File.Exists(target));
            check(kept);
        }, ct, shared: true));
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.Equal("restored", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 1, "redo", ct)).State);
        }, ct, shared: true));
        check(source);
        check(target);
        if (compressedFolder) Assert.True(File.GetAttributes(Path.GetDirectoryName(target)!).HasFlag(FileAttributes.Compressed));
        Assert.False(File.Exists(kept));
        f.CheckHistory(1, 1);
        File.SetAttributes(source, FileAttributes.Normal);
        File.SetAttributes(target, FileAttributes.Normal);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReadOnly | FileAttributes.NotContentIndexed)]
    [InlineData(FileAttributes.SparseFile | FileAttributes.ReadOnly)]
    public Task EngineMoveFidelitySurvivesHistoryAndRestart(FileAttributes attributes) =>
        CheckMoveFidelityAsync(attributes, compressedInput: false, compressedOutput: false);

    [LocalCopyCompressionTheory]
    [InlineData(true, false, FileAttributes.Compressed | FileAttributes.Hidden)]
    [InlineData(false, true, FileAttributes.System | FileAttributes.ReadOnly)]
    [InlineData(false, true, FileAttributes.SparseFile | FileAttributes.Hidden)]
    public Task EngineMoveFidelityIgnoresDestinationCompression(bool compressedInput, bool compressedOutput, FileAttributes attributes) =>
        CheckMoveFidelityAsync(attributes, compressedInput, compressedOutput);

    private static async Task CheckMoveFidelityAsync(FileAttributes attributes, bool compressedInput, bool compressedOutput)
    {
        var f = new ProfileFixture();
        var input = Directory.CreateDirectory(f.Input("photos")).FullName;
        var output = Directory.CreateDirectory(f.Output("albums")).FullName;
        if (compressedInput) NtfsTestFile.EnableNtfsCompression(input);
        if (compressedOutput) NtfsTestFile.EnableNtfsCompression(output);
        const string name = "Résumé-東京-🌿.bin";
        var source = Path.Combine(input, name);
        var target = Path.Combine(output, name);
        var check = NtfsTestFile.WriteFidelitySource(source, attributes, emptyRanges: false);
        var original = FileRevision.Read(source);
        var id = LocalCopyPilot.ReserveMove(f.Profile, source, target, original);
        void CheckLocation(bool atTarget)
        {
            var path = atTarget ? target : source;
            check(path);
            // A rename may change the NTFS change time, never the file ID.
            Assert.Equal(original.Split('.').Take(5), FileRevision.Read(path).Split('.').Take(5));
            Assert.False(File.Exists(atTarget ? source : target));
            Assert.False(File.Exists(Path.Combine(f.Profile, $"undo-{id:N}.kept")));
            Assert.Equal(compressedInput, File.GetAttributes(input).HasFlag(FileAttributes.Compressed));
            Assert.Equal(compressedOutput, File.GetAttributes(output).HasFlag(FileAttributes.Compressed));
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = timeout.Token;
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            var receipt = await LocalCopyPilot.SubmitMoveAsync(client, f.Profile, id, epoch, ct);
            Assert.Equal("completed", receipt.Status);
            Assert.Equal("moved", receipt.Reason);
            Assert.True(receipt.UndoEligible);
        }, ct, shared: true));
        CheckLocation(atTarget: true);

        // Each command runs after a fresh process reopens the durable move receipt.
        foreach (var (command, version, state) in new[] { ("undo", 0, "undone"), ("redo", 1, "restored") })
        {
            Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
            {
                var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
                var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
                var history = await ApplyHistory(client, epoch, receipt, HistoryCommand(), version, command, ct);
                Assert.Equal(state, history.State);
                Assert.Equal(FileRevision.Read(command == "undo" ? source : target), history.Revision);
            }, ct, shared: true));
            CheckLocation(atTarget: command == "redo");
        }
        f.CheckHistory(1, 1);
        File.SetAttributes(target, FileAttributes.Normal);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData("sparse-data-written")]
    [InlineData("sparse-range-extended")]
    [InlineData("before-promotion")]
    [InlineData("after-promotion")]
    [InlineData("after-receipt")]
    public async Task EngineFileFidelitySparseCrashNeverRepeatsAPublication(string cut)
    {
        var f = new ProfileFixture();
        const string name = "sparse.bin";
        var folder = Directory.CreateDirectory(f.Output("sub")).FullName;
        var target = Path.Combine(folder, name);
        var source = f.Input(name);
        NtfsTestFile.WriteSparseSource(source, false);
        File.WriteAllText(f.Output(name), "unrelated");
        var hash = Hash(source);
        var id = LocalCopyPilot.ReserveShared(f.Profile, source, target);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        bool visible = cut is "after-promotion" or "after-receipt";
        Assert.Equal(visible ? 1 : 0, await WithServiceAsync(f.Profile, id, cut, async client =>
        {
            var failure = await Assert.ThrowsAsync<IpcException>(() => LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
            Assert.Equal(IpcErrorKind.Transport, failure.Kind);
        }, ct, shared: true));
        Assert.Equal(visible, File.Exists(target));
        var evidence = Directory.GetFiles(folder).ToDictionary(path => path, Hash);
        Assert.NotEmpty(evidence);
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
            Assert.Equal(cut == "after-receipt" ? "completed" : "needsReview", receipt.Status);
            Assert.Equal(cut == "after-receipt", receipt.UndoEligible);
            Assert.Equal(receipt, await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
        }, ct, shared: true));
        Assert.Equal(evidence.Keys.Order(), Directory.GetFiles(folder).Order());
        foreach (var (path, digest) in evidence) Assert.Equal(digest, Hash(path));
        Assert.Equal(hash, Hash(source));
        Assert.Equal("unrelated", File.ReadAllText(f.Output(name)));
        if (visible)
        {
            Assert.Equal(hash, Hash(target));
            Assert.True(File.GetAttributes(target).HasFlag(FileAttributes.SparseFile));
        }
        f.CheckHistory(1, cut == "after-receipt" ? 1 : 0);
        Directory.Delete(f.Root, true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EngineFileFidelityLateCollisionCannotPublishOnReplay(bool shared)
    {
        var f = new ProfileFixture(shared);
        var source = f.Input("collision.bin");
        var target = f.Output("collision.bin");
        NtfsTestFile.WriteSparseSource(source, false);
        var original = Hash(source);
        var id = shared ? LocalCopyPilot.ReserveShared(f.Profile, source, target)
            : LocalCopyPilot.Reserve(f.Profile, source, target);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = deadline.Token;
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, "hold-before-promotion", async client =>
        {
            var marker = Path.Combine(f.Profile, "promotion.ready");
            var pending = LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            Assert.False(pending.IsCompleted);
            try
            {
                using var winner = File.Open(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                winner.Write("other writer"u8);
            }
            finally { File.Delete(marker); }
            var receipt = await pending;
            Assert.Equal("needsReview", receipt.Status);
            Assert.Equal("ownershipUncertain", receipt.Reason);
            Assert.False(receipt.UndoEligible);
        }, ct, shared));

        // A late refusal retains the verified partial as evidence. Even
        // after the competing writer vacates the name, replay is read-only.
        var stage = Assert.Single(Directory.EnumerateFiles(f.Output(""), "*.sumafile-partial"));
        var revision = FileRevision.Read(stage);
        Assert.Equal(original, Hash(stage));
        Assert.Equal("other writer", File.ReadAllText(target));
        File.Move(target, target + ".winner");
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
            Assert.Equal("needsReview", receipt.Status);
            Assert.Equal(receipt, await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct));
        }, ct, shared));
        Assert.False(File.Exists(target));
        Assert.Equal("other writer", File.ReadAllText(target + ".winner"));
        Assert.Equal(revision, FileRevision.Read(stage));
        Assert.Equal(original, Hash(stage));
        Assert.Equal(original, Hash(source));
        f.CheckHistory(1, 0);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task EngineFileFidelityExcludesStagingWritersAtPublication(bool sparse, bool changeTime)
    {
        var f = new ProfileFixture();
        const string name = "guarded.bin";
        if (sparse) NtfsTestFile.WriteSparseSource(f.Input(name), false);
        var id = f.Reserve(name);
        var hash = Hash(f.Input(name));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        Assert.Equal(changeTime ? 0 : 1, await WithServiceAsync(f.Profile, id, "hold-before-promotion", async client =>
        {
            var pending = LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            var marker = Path.Combine(f.Profile, "promotion.ready");
            while (!File.Exists(marker) && !pending.IsCompleted) await Task.Delay(10, ct);
            Assert.False(pending.IsCompleted);
            try
            {
                var stage = Assert.Single(Directory.EnumerateFiles(f.Output(""), "*.sumafile-partial"));
                Assert.Throws<IOException>(() => File.Open(stage, FileMode.Open, FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete).Dispose());
                Assert.Throws<IOException>(() => File.Move(stage, stage + ".moved"));
                // NTFS can honor an attributes-only change even while the
                // original read handle excludes competing content writers.
                if (changeTime)
                    File.SetLastWriteTimeUtc(f.Input(name), new DateTime(2021, 4, 6, 9, 0, 0, DateTimeKind.Utc));
            }
            finally { File.Delete(marker); }
            var receipt = await pending;
            Assert.Equal(changeTime ? "needsReview" : "completed", receipt.Status);
            Assert.Equal(!changeTime, receipt.UndoEligible);
        }, ct, shared: true));
        if (changeTime) Assert.False(File.Exists(f.Output(name)));
        else Assert.Equal(hash, Hash(f.Output(name)));
        Assert.Equal(hash, Hash(f.Input(name)));
        f.CheckHistory(1, changeTime ? 0 : 1);
        Directory.Delete(f.Root, recursive: true);
    }
}
