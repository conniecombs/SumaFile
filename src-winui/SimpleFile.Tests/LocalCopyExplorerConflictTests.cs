using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static async Task AssertNoExplorerSubmissionAsync(ProfileFixture f, TransferManagerViewModel manager,
        PilotSession peer, CancellationToken ct)
    {
        Assert.Empty(manager.Operations);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        Assert.Equal(0, (await peer.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerReviewedSkipHasOneReceiptAndNoUndoAcrossReplay(bool folder) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var input = folder ? f.Input("books") : route.Input;
            var output = folder ? f.Output("books") : route.Output;
            var names = new[] { "page.txt", folder ? @"写真\page.txt" : "second.txt", "new.bin" };
            var sources = names.Select(name => Path.Combine(input, name)).ToArray();
            var targets = names.Select(name => Path.Combine(output, name)).ToArray();
            for (var i = 0; i < names.Length; i++)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(sources[i])!);
                Directory.CreateDirectory(Path.GetDirectoryName(targets[i])!);
                File.WriteAllText(sources[i], $"input {i}");
                if (i < 2) File.WriteAllText(targets[i], $"owned {i}");
            }
            var originals = targets[..2].Select(FileRevision.Read).ToArray();
            Task<TransferOperationViewModel[]> Queue(Func<EngineConflictReview, Task<bool>>? review) =>
                folder ? route.EnqueueFolderAsync(manager, input, route.Output, null, review)
                       : route.EnqueueAsync(manager, sources, output, false, true, null, review);
            var reviews = 0;
            async Task<bool> Review(EngineConflictReview choice, bool accept)
            {
                reviews++;
                Assert.Equal(1, choice.NewFiles);
                Assert.Equal(targets[..2].Order(StringComparer.Ordinal), choice.Existing.Order(StringComparer.Ordinal));
                // No ticket, source handle or destination handle may survive into a prompt.
                await Task.Yield();
                foreach (var file in sources.Concat(targets[..2]))
                    using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None)) { }
                await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
                return accept;
            }

            await Assert.ThrowsAnyAsync<IOException>(() => Queue(null));
            Assert.Empty(await Queue(choice => Review(choice, false)));
            Assert.Equal(1, reviews);
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.False(File.Exists(targets[2]));
            var rows = await Queue(choice => Review(choice, true));
            Assert.Equal(2, reviews);
            Assert.Equal(3, rows.Length);
            await Task.WhenAll(rows.Select(row => row.CompletionTask)).WaitAsync(ct);

            var page = await peer.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
            Assert.Equal(9, page.HighWater);
            var receipts = new Dictionary<Guid, LocalCopyReceipt>();
            for (var i = 0; i < names.Length; i++)
            {
                var row = Assert.Single(rows, row => Assert.Single(row.Sources) == sources[i]);
                var skipped = i < 2;
                Assert.Equal(skipped ? TransferOperationStatus.Skipped : TransferOperationStatus.Completed, row.Status);
                Assert.False(row.CanRetry);
                var id = Guid.ParseExact(row.OperationId!, "N");
                var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
                var receipt = Assert.IsType<LocalCopyReceipt>(snapshot.Receipt);
                Assert.True(snapshot.Acknowledged);
                Assert.Equal(targets[i], receipt.Destination);
                Assert.Equal(skipped ? "failed" : "completed", receipt.Status);
                Assert.Equal(!skipped, receipt.UndoEligible);
                if (skipped)
                {
                    Assert.Equal("destinationExists", receipt.Reason);
                    Assert.Equal(originals[i], FileRevision.Read(targets[i]));
                }
                Assert.Equal($"input {i}", File.ReadAllText(sources[i]));
                Assert.Equal(skipped ? $"owned {i}" : $"input {i}", File.ReadAllText(targets[i]));
                var events = page.Entries.Where(item => item.OperationId == row.OperationId).ToArray();
                Assert.Equal(["accepted", receipt.Status, "acknowledged"], events.Select(item => item.State));
                Assert.Equal(receipt, events[1].Receipt);
                receipts.Add(id, receipt);
            }

            // A previously skipped name becoming free is not authorization to copy.
            var published = FileRevision.Read(targets[2]);
            File.Move(targets[0], targets[0] + ".held");
            foreach (var (id, receipt) in receipts)
                Assert.Equal(receipt, await LocalCopyPilot.GetReceiptAsync(peer.Client, f.Profile, id, ct));
            Assert.Equal(9, await LocalCopyReplay.CatchUpAsync(peer.Client, f.Profile, 1, ct));
            Assert.Equal(page.Entries, (await peer.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).Entries);
            Assert.False(File.Exists(targets[0]));
            Assert.Equal("owned 0", File.ReadAllText(targets[0] + ".held"));
            Assert.Equal(published, FileRevision.Read(targets[2]));
            f.CheckHistory(3, 1);
        });

    [LocalEngineTheory]
    [InlineData("source")]
    [InlineData("occupied")]
    [InlineData("removed")]
    [InlineData("new-collision")]
    [InlineData("parent")]
    [InlineData("tree")]
    public Task ExplorerInvalidatesTheWholeReviewOnChangesBeforeConfirmation(string change) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var input = Directory.CreateDirectory(f.Input("books")).FullName;
            var output = Directory.CreateDirectory(f.Output("books")).FullName;
            var source = Path.Combine(input, "page");
            var occupied = Path.Combine(output, "page");
            var fresh = Path.Combine(input, "new");
            var destination = Path.Combine(output, "new");
            File.WriteAllText(source, "src");
            File.WriteAllText(occupied, "old");
            File.WriteAllText(fresh, "fresh");
            var reviewed = false;
            Task<bool> ChangeDuringReview(EngineConflictReview choice)
            {
                Assert.Equal(occupied, Assert.Single(choice.Existing));
                Assert.Equal(1, choice.NewFiles);
                switch (change)
                {
                    case "source":
                    case "occupied":
                        // Swap the entry without changing its length or last write time.
                        var path = change == "source" ? source : occupied;
                        var replacement = Path.Combine(f.Root, "replacement");
                        File.WriteAllText(replacement, "new");
                        File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));
                        File.Move(replacement, path, true);
                        break;
                    case "removed": File.Move(occupied, occupied + ".held"); break;
                    case "new-collision": File.WriteAllText(destination, "rival"); break;
                    case "parent":
                        // Preserve the file identity, changing only its containing folder.
                        Directory.Move(output, output + ".held");
                        Directory.CreateDirectory(output);
                        File.Move(Path.Combine(output + ".held", "page"), occupied);
                        break;
                    case "tree": File.WriteAllText(Path.Combine(input, "added"), "new member"); break;
                }
                reviewed = true;
                return Task.FromResult(true);
            }
            await Assert.ThrowsAnyAsync<IOException>(() => change == "tree"
                ? route.EnqueueFolderAsync(manager, input, route.Output, null, ChangeDuringReview)
                : route.EnqueueAsync(manager, [fresh, source], output, false, true, null, ChangeDuringReview));
            Assert.True(reviewed);
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.Equal(change == "source" ? "new" : "src", File.ReadAllText(source));
            if (change == "removed") Assert.False(File.Exists(occupied));
            else Assert.Equal(change == "occupied" ? "new" : "old", File.ReadAllText(occupied));
            if (change == "new-collision") Assert.Equal("rival", File.ReadAllText(destination));
            else Assert.False(File.Exists(destination));
            Assert.False(File.Exists(Path.Combine(output, "added")));
        });

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerQueuedSkipNeverTurnsIntoACopyOrSkipsANewOwner(bool replace) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var existing = f.Output("occupied");
            var sources = new[] { f.Input("occupied"), f.Input("raced"), f.Input("fresh") };
            foreach (var path in sources) File.WriteAllText(path, "source");
            File.WriteAllText(existing, "original");
            var release = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = manager.EnqueueEngineCopy(f.Input("busy"), route.Output, (_, _) => release.Task);
            var rows = await route.EnqueueAsync(manager, sources, route.Output, false, true, null, choice =>
            {
                Assert.Equal(existing, Assert.Single(choice.Existing));
                Assert.Equal(2, choice.NewFiles);
                return Task.FromResult(true);
            });
            Assert.Equal(3, rows.Length);
            Assert.All(rows, row => Assert.Equal(TransferOperationStatus.Queued, row.Status));
            File.Move(existing, existing + ".held");
            if (replace) File.WriteAllText(existing, "replacement");
            File.WriteAllText(f.Output("raced"), "other writer");
            release.SetResult(TransferOperationStatus.Completed);
            await blocker.CompletionTask.WaitAsync(ct);
            await Task.WhenAll(rows.Select(row => row.CompletionTask)).WaitAsync(ct);
            foreach (var source in sources[..2])
            {
                var stale = Assert.Single(rows, row => row.Sources.Single() == source);
                Assert.Equal(TransferOperationStatus.Failed, stale.Status);
                Assert.Null(stale.OperationId);
                Assert.False(stale.CanRetry);
            }
            Assert.Equal("original", File.ReadAllText(existing + ".held"));
            if (replace) Assert.Equal("replacement", File.ReadAllText(existing));
            else Assert.False(File.Exists(existing));
            Assert.Equal("other writer", File.ReadAllText(f.Output("raced")));
            Assert.Equal("source", File.ReadAllText(f.Output("fresh")));
            Assert.Single(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
            Assert.Equal(3, (await peer.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
            f.CheckHistory(1, 1);
        });

    [LocalEngineTheory]
    [InlineData("same-file")]
    [InlineData("source-stream")]
    [InlineData("target-stream")]
    public Task ExplorerRejectsUnsafeConflictsBeforePrompting(string issue) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var file = f.Input("item");
            var output = f.Output("item");
            File.WriteAllText(file, "input");
            if (issue == "same-file") Assert.True(CreateHardLinkW(output, file, IntPtr.Zero));
            else
            {
                File.WriteAllText(output, "owned");
                File.WriteAllText((issue == "source-stream" ? file : output) + ":other", "stream");
            }
            var prompted = false;
            await Assert.ThrowsAnyAsync<IOException>(() =>
                route.EnqueueAsync(manager, [file], route.Output, false, true, null, _ =>
                {
                    prompted = true;
                    return Task.FromResult(true);
                }));
            Assert.False(prompted);
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.Equal("input", File.ReadAllText(file));
            Assert.Equal(issue == "same-file" ? "input" : "owned", File.ReadAllText(output));
            if (issue != "same-file")
                Assert.Equal("stream", File.ReadAllText((issue == "source-stream" ? file : output) + ":other"));
        });
}
