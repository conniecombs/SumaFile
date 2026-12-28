using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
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
