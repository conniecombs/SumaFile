using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool DeviceIoControl(SafeFileHandle file, uint code, nint input, uint inputSize,
        nint output, uint outputSize, out uint returned, nint overlapped);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    private static void WriteSparseSource(string path, bool emptyRanges)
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

    [LocalCopyServiceTheory]
    [InlineData(false, FileAttributes.ReadOnly, false)]
    [InlineData(true, FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed, false)]
    [InlineData(false, FileAttributes.SparseFile, true)]
    [InlineData(true, FileAttributes.SparseFile | FileAttributes.ReadOnly | FileAttributes.Hidden, false)]
    public async Task EngineFileFidelitySurvivesHistoryAndRestart(bool nested, FileAttributes attributes, bool emptyRanges)
    {
        var f = new ProfileFixture();
        const string name = "Résumé-東京-🌿.bin";
        var source = f.Input(nested ? Path.Combine("photos", name) : name);
        var target = f.Output(nested ? Path.Combine("albums", name) : name);
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var sparse = attributes.HasFlag(FileAttributes.SparseFile);
        if (sparse) WriteSparseSource(source, emptyRanges);
        else File.WriteAllText(source, "preserve basic NTFS metadata");
        var created = new DateTime(2020, 1, 8, 6, 7, 8, DateTimeKind.Utc).AddTicks(12345);
        var modified = created.AddDays(4).AddTicks(319);
        File.SetCreationTimeUtc(source, created);
        File.SetLastWriteTimeUtc(source, modified);
        File.SetAttributes(source, FileAttributes.Archive | (attributes & ~FileAttributes.SparseFile));
        var hash = Hash(source);
        void Check(string path)
        {
            const FileAttributes mask = FileAttributes.ReadOnly | FileAttributes.NotContentIndexed |
                FileAttributes.Hidden | FileAttributes.System | FileAttributes.SparseFile;
            Assert.Equal(attributes, File.GetAttributes(path) & mask);
            Assert.Equal(hash, Hash(path));
            Assert.Equal(created, File.GetCreationTimeUtc(path));
            Assert.Equal(modified, File.GetLastWriteTimeUtc(path));
            if (!sparse) return;
            Assert.Equal(12 * 1024 * 1024 + 29, new FileInfo(path).Length);
            // The sparse bit alone does not prove that the holes survived.
            var low = GetCompressedFileSizeW(path, out var high);
            Assert.Equal(0U, high);
            Assert.True(low < 1024 * 1024, $"Allocated {low} bytes for a sparse file");
        }

        Check(source);
        var id = LocalCopyPilot.ReserveShared(f.Profile, source, target);
        var kept = Path.Combine(f.Profile, $"undo-{id:N}.kept");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        Assert.Equal(1, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.SubmitAsync(client, f.Profile, id, ct);
            Assert.Equal("completed", receipt.Status);
            Check(target);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.Equal("undone", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 0, "undo", ct)).State);
            Assert.False(File.Exists(target));
            Check(kept);
        }, ct, shared: true));
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var receipt = await LocalCopyPilot.GetReceiptAsync(client, f.Profile, id, ct);
            var epoch = (await client.GetLocalCopyAdmissionAsync(ct)).Epoch;
            Assert.Equal("restored", (await ApplyHistory(client, epoch, receipt, HistoryCommand(), 1, "redo", ct)).State);
        }, ct, shared: true));
        Check(source);
        Check(target);
        Assert.False(File.Exists(kept));
        f.CheckHistory(1, 1);
        File.SetAttributes(source, FileAttributes.Normal);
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
        WriteSparseSource(source, false);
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
        WriteSparseSource(source, false);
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
        if (sparse) WriteSparseSource(f.Input(name), false);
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
