using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    // Exercise the same selection, review and cleanup code on every run.
    // Only an explicit SecondDrive also exercises a real volume change.
    [StagedFact]
    public async Task ReviewedTreesReopenPendingNamesAndVerifyEveryCreatedParent()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "tree-pairs");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var profile = BackgroundTransfers.Profile;
        await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
        using (var peer = new VolumeFixture(root))
        {
            var local = Directory.CreateDirectory(Path.Combine(root, "tree-pair-local")).FullName;
            foreach (var pair in new[] { (local, peer.Root), (peer.Root, local) })
            {
                using var route = new ExplorerEngineRoute(BackgroundTransfers.Install, profile, pair.Item1, pair.Item2);
                await QualifyTreePairAsync(route, profile, session, peer, crossVolume: false, ct);
            }
        }
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        await using var reopened = await BackgroundRuntime.OpenAsync(ct, containment);
        Assert.Equal(6, (await FolderReceiptsAsync(reopened, ct)).Length);
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }

    private static async Task QualifyTreePairAsync(ExplorerEngineRoute route, string profile, PilotSession session,
        VolumeFixture fixture, bool crossVolume, CancellationToken ct)
    {
        var direction = route.Input == fixture.Root ? "from" : "to";
        var source = fixture.Create(route.Input, $"copy-{direction}");
        var target = fixture.Create(route.Output, Path.GetFileName(source));
        var nested = fixture.Create(source, "nested");
        var missing = Path.Combine(target, "nested");
        var kept = Path.Combine(target, "same.txt");
        var old = fixture.Seed(kept);
        var fresh = fixture.Seed(Path.Combine(source, "same.txt"));
        var leaf = fixture.Seed(Path.Combine(nested, "leaf.txt"));
        var prompt = new EngineFolderRequest(plan =>
        {
            Assert.Equal(missing, Assert.Single(plan.NewFolders));
            return Task.FromResult(true);
        });
        await Assert.ThrowsAsync<OperationCanceledException>(() => route.EnqueueFolderAsync(new(), source,
            route.Output, null, _ => throw new OperationCanceledException(), prompt, () => true));
        var pending = BackgroundConflict.Read();
        Assert.True(pending.Tree);
        Assert.False(Directory.Exists(missing));
        var alternative = Path.Combine(target, "same (2).txt");
        var copies = await route.ReviewInterruptedAsync(new(), pending, answer =>
        {
            Assert.Equal(alternative, Assert.Single(answer.Alternatives));
            answer.KeepBoth = true;
            return Task.FromResult(true);
        }, () => true, prompt);
        await VerifyFolderAsync(missing);
        Assert.Equal(2, copies.Length);
        foreach (var row in copies)
            Assert.True(await row.CompletionTask.WaitAsync(ct) == TransferOperationStatus.Completed, row.ErrorMessage);
        Assert.False(BackgroundConflict.Pending);
        Assert.Equal(old, Fingerprint(kept));
        Assert.Equal(fresh, Fingerprint(alternative));
        Assert.Equal(leaf, Fingerprint(Path.Combine(missing, "leaf.txt")));

        var tree = fixture.Create(route.Input, $"move-{direction}");
        var branch = fixture.Create(tree, "new");
        var original = Path.Combine(branch, "entry.bin");
        var payload = fixture.Seed(original);
        var destination = Path.Combine(route.Output, Path.GetFileName(tree));
        var output = Path.Combine(destination, "new", "entry.bin");
        var move = Assert.Single(await route.EnqueueMoveFolderAsync(new(), tree, route.Output, items =>
        {
            Assert.Equal(crossVolume, Assert.Single(items).Verified);
            return Task.FromResult(true);
        }, () => true, new(plan => Task.FromResult(plan.NewFolders.Count == 2))));
        await VerifyFolderAsync(destination);
        await VerifyFolderAsync(Path.GetDirectoryName(output)!);
        Assert.True(await move.CompletionTask.WaitAsync(ct) == TransferOperationStatus.Completed, move.ErrorMessage);
        Assert.False(File.Exists(original));
        Assert.True(Directory.Exists(branch));
        Assert.Equal(payload, Fingerprint(output));
        var id = Guid.ParseExact(move.OperationId!, "N");
        var receipt = await LocalCopyPilot.GetReceiptAsync(session.Client, profile, id, ct);
        Assert.Equal(crossVolume ? "verifiedMove" : "moved", receipt.Reason);

        async Task VerifyFolderAsync(string path)
        {
            var page = await session.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
            var matches = new List<SimpleFile.Ipc.LocalCopyReceipt>();
            while (true)
            {
                matches.AddRange(page.Entries.Select(entry => entry.Receipt).OfType<SimpleFile.Ipc.LocalCopyReceipt>()
                    .Where(record => record.Destination == path && record.Reason == "folderCreated"));
                if (!page.HasMore) break;
                page = await session.Client.GetLocalCopyPageAsync(page.Epoch, page.NextSequence, page.HighWater, 64, ct);
            }
            var creation = Assert.Single(matches);
            fixture.Track(path, creation.Revision!);
            var key = Guid.ParseExact(creation.OperationId, "N");
            var ticket = LocalCopyPilot.ReadIntent(profile, key, ct);
            Assert.Equal(crossVolume ? 12 : 11, ticket.Layout);
            Assert.True(LocalCopyPilot.MatchesFolderReceipt(ticket, creation.Revision));
            Assert.Equal(creation, await LocalCopyPilot.GetReceiptAsync(session.Client, profile, key, ct));
        }
    }
}
