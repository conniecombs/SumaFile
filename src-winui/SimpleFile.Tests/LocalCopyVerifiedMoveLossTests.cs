using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Model a durable receipt with older directory entries on either volume.
    // Restore the real earlier names while the service is stopped.
    [LocalCopyServiceTheory]
    [InlineData(false, "input")]
    [InlineData(false, "output")]
    [InlineData(false, "both")]
    [InlineData(true, "input")]
    [InlineData(true, "output")]
    [InlineData(true, "both")]
    public async Task LocalVerifiedMoveNeverReplaysLostRenamesAcrossTwoRestarts(bool undone, string loss)
    {
        using var f = new VerifiedMoveFixture(nested: true);
        var expected = File.ReadAllBytes(f.Source);
        var receipt = await f.PublishAsync(undo: undone);
        var stage = RecordedStage(f);
        var original = undone ? f.Source : f.Retained;
        var copy = undone ? f.Parked : f.Target;
        if (loss is "input" or "both")
        {
            var previous = undone ? f.Retained : f.Source;
            File.Move(original, previous);
            original = previous;
        }
        if (loss is "output" or "both")
        {
            var previous = undone ? f.Target : stage;
            File.Move(copy, previous);
            copy = previous;
        }

        var names = new[] { f.Source, f.Retained, f.Target, f.Parked, stage };
        var revisions = names.Where(File.Exists).ToDictionary(path => path, path => FileRevision.Read(path));
        Assert.Equal(2, revisions.Count);
        Assert.True(LocalCopyPilot.SameMovedFile(f.Original, revisions[original]));
        Assert.NotNull(receipt.Revision);
        Assert.True(LocalCopyPilot.SameMovedFile(receipt.Revision, revisions[copy]));

        void CheckFiles()
        {
            foreach (var path in names)
            {
                if (revisions.TryGetValue(path, out var revision))
                {
                    Assert.Equal(revision, FileRevision.Read(path));
                    Assert.Equal(expected, File.ReadAllBytes(path));
                }
                else Assert.False(Path.Exists(path));
            }
        }

        var version = undone ? 1 : 0;
        var command = HistoryCommand();
        LocalCopyHistory? first = null;
        for (var start = 0; start < 2; start++)
        {
            await f.RunAsync(async (client, epoch, ct) =>
            {
                var history = await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct);
                Assert.Equal(version, history.Version);
                Assert.Equal(undone ? "undone" : "moved", history.State);
                first ??= history;
                Assert.Equal(first with { Epoch = epoch }, history);
                Assert.Equal(receipt, await f.Move(client, epoch, ct));
                CheckFiles();
                await RefuseVerifiedMoveAsync(() => ApplyHistory(client, epoch, receipt, command,
                    version, undone ? "redo" : "undo", ct));
                Assert.Equal(history, await client.GetLocalCopyHistoryAsync(epoch, f.Operation, ct));
                Assert.Equal(3, (await client.GetLocalCopyPageAsync(epoch, 0, 0, 8, ct)).HighWater);
            }, promotions: 0);
            CheckFiles();
        }
        f.Files.CheckHistory(1, 1);
    }

    private static string RecordedStage(VerifiedMoveFixture f)
    {
        using var db = new LocalDatabase(f.Ticket, readOnly: true);
        using var row = db.Prepare("SELECT path FROM copy_stage JOIN copy_attempt USING(intent_digest)");
        Assert.True(row.Read());
        var path = row.Text(0);
        Assert.False(row.Read());
        Assert.Equal(Path.GetDirectoryName(f.Target), Path.GetDirectoryName(path));
        Assert.EndsWith(".sumafile-partial", path, StringComparison.Ordinal);
        return path;
    }
}
