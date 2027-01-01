using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [StagedFact]
    public async Task SparseCopyKeepsBytesAttributesAndInheritedAccessAcrossRestarts()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "sparse-profile");
        var input = Directory.CreateDirectory(Path.Combine(root, "sparse-input"));
        var output = Directory.CreateDirectory(Path.Combine(root, "sparse-output"));
        var source = Path.Combine(input.FullName, "sparse.bin");
        var target = Path.Combine(output.FullName, "sparse.bin");
        var reference = Path.Combine(output.FullName, "inherited.bin");
        const FileAttributes attributes = FileAttributes.SparseFile | FileAttributes.Hidden | FileAttributes.NotContentIndexed;
        var checkFile = NtfsTestFile.WriteFidelitySource(source, attributes, emptyRanges: false);
        NtfsTestFile.SetDistinctAccess(source, output);
        var ea = NtfsTestFile.WriteTestEa(source, 71);
        File.WriteAllText(reference, "destination inheritance sample");
        var inputAccess = NtfsTestFile.OwnerAndAccess(source);
        var outputAccess = NtfsTestFile.OwnerAndAccess(reference);
        Assert.NotEqual(inputAccess, outputAccess);
        var sourceRevision = FileRevision.Read(source);
        void Check(string path)
        {
            Assert.Equal(sourceRevision, FileRevision.Read(source));
            Assert.Equal(inputAccess, NtfsTestFile.OwnerAndAccess(source));
            Assert.Equal(outputAccess, NtfsTestFile.OwnerAndAccess(path));
            checkFile(source);
            checkFile(path);
            NtfsTestFile.AssertTestEa(source, ea);
            NtfsTestFile.AssertTestEa(path, ea);
        }

        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var profile = BackgroundTransfers.Profile;
        Guid id;
        string published;
        await using (var session = await BackgroundRuntime.OpenAsync(ct, containment))
        {
            id = LocalCopyPilot.ReserveShared(profile, source, target);
            var receipt = await LocalCopyPilot.SubmitAsync(session.Client, profile, id, ct);
            Assert.Equal("published", receipt.Reason);
            published = Assert.IsType<string>(receipt.Revision);
            Check(target);
            Assert.True(await BackgroundRuntime.StopAsync(ct));
        }
        var parked = Path.Combine(profile, $"undo-{id:N}.kept");
        foreach (var undo in new[] { true, false })
        {
            await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
            await using var view = new PilotDesktopController(BackgroundTransfers.Install, profile, false);
            var item = Assert.Single((await view.RefreshAsync(true, ct)).Copies);
            Assert.Equal(id, item.Id);
            Assert.True(undo ? item.UndoEligible : item.RedoEligible);
            await view.ChangeHistoryAsync(item, ct);
            var path = undo ? parked : target;
            Assert.False(File.Exists(undo ? target : parked));
            Assert.True(LocalCopyPilot.SameMovedFile(published, FileRevision.Read(path)));
            Check(path);
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(session.Client, profile, id, ct);
            Assert.Equal(1, snapshot.ReceiptCount);
            Assert.Equal(published, snapshot.Receipt?.Revision);
            Assert.True(snapshot.Acknowledged);
            Assert.True(await BackgroundRuntime.StopAsync(ct));
        }
    }

    [StagedFact]
    public async Task SavedTransfersRejectNewStreamsAndHardLinksBeforeArchiving()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "legacy-metadata");
        var input = Directory.CreateDirectory(Path.Combine(root, "saved-metadata-source")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "saved-metadata-target")).FullName;
        var store = new TransferQueueStore();
        using (WriterModeGate.EnterOrdinary())
        {
            foreach (var move in new[] { false, true })
            foreach (var extension in new[] { ".stream", ".link" })
            {
                var path = Path.Combine(input, (move ? "move" : "copy") + extension);
                File.WriteAllText(path, "selected bytes");
                using var ticket = store.Reserve([path], output, move);
            }
        }

        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
        var choices = BackgroundQueue.Available(ct);
        Assert.Equal(4, choices.Length);
        foreach (var item in choices)
        {
            var source = item.Job.FirstSource;
            var stream = Path.GetExtension(source) == ".stream";
            var extra = source + (stream ? ":notes" : ".other");
            var review = BackgroundQueue.Prepare(item, ct);
            if (stream) File.WriteAllText(extra, "extra bytes");
            else NtfsTestFile.Link(extra, source);
            Assert.Throws<IOException>(() => BackgroundQueue.TransferOwnership(review, ct));
            Assert.Throws<IOException>(() => BackgroundQueue.Prepare(item, ct));
            var ordinary = store.TicketPrefix(item.Job.Id) + ".queue";
            Assert.Equal(item.Hash, Fingerprint(ordinary));
            Assert.False(File.Exists(Path.Combine(BackgroundTransfers.Profile, $"legacy-{item.Job.Id:N}.saved")));
            Assert.Equal("selected bytes", File.ReadAllText(source));
            Assert.Equal(stream ? "extra bytes" : "selected bytes", File.ReadAllText(extra));
        }
        Assert.Empty(Directory.EnumerateFileSystemEntries(output));
        Assert.Equal(0, (await session.Client.GetLocalCopyPageAsync(session.Epoch, 0, 0, 64, ct)).HighWater);
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        Assert.Equal(4, store.Available().Count);
    }
}
