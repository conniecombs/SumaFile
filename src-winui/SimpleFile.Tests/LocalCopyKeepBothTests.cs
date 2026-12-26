using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ExplorerKeepBothRejectsLinkedPairsBeforeQueueingOtherFiles(bool sourceLinked) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("one.txt");
            var other = f.Input("two.txt");
            var original = f.Output("one.txt");
            File.WriteAllText(source, "new");
            File.WriteAllText(other, "second");
            File.WriteAllText(original, "existing");
            Assert.True(CreateHardLinkW(f.Input("extra-link"), sourceLinked ? source : original, IntPtr.Zero));
            var reviewed = false;
            await Assert.ThrowsAsync<IOException>(() => route.EnqueueAsync(manager, [other, source], route.Output,
                false, true, null, choice =>
                {
                    reviewed = true;
                    Assert.Empty(choice.Alternatives);
                    choice.KeepBoth = true;
                    return Task.FromResult(true);
                }));
            Assert.True(reviewed);
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.Equal("existing", File.ReadAllText(original));
            Assert.False(File.Exists(f.Output("two.txt")));
        });

    [LocalCopyServiceTheory]
    [InlineData("file.txt\u2002", "another.txt")]
    [InlineData("file.txt", "another.txt\u2002")]
    public void ExplorerKeepBothRefusesUnicodeTrimmingBeforeTicketCreation(string sourceName, string destinationName)
    {
        var f = new ProfileFixture();
        var source = f.Input(sourceName);
        var existing = f.Output(sourceName);
        File.WriteAllText(source, "source");
        File.WriteAllText(existing, "existing");
        Assert.Throws<InvalidDataException>(() => LocalCopyPilot.ReserveKeepBoth(f.Profile, source,
            f.Output(destinationName), FileRevision.Read(source), FileRevision.Read(existing)));
        Assert.Empty(Directory.GetFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerKeepBothReviewsExactAlternativesAndUndoesOnlyTheNewCopy(bool folder) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var input = folder ? f.Input("books") : route.Input;
            var output = folder ? f.Output("books") : route.Output;
            // The original and its first candidate are both selected. The second
            // candidate already exists under another casing on the target.
            const string first = "report.tar.gz";
            const string fresh = "REPORT.TAR (2).GZ";
            var second = folder ? @"写真\report.tar.gz" : "notes";
            var names = new[] { first, fresh, second };
            var sources = names.Select(name => Path.Combine(input, name)).ToArray();
            var targets = names.Select(name => Path.Combine(output, name)).ToArray();
            var reserved = Path.Combine(output, "Report.Tar (3).Gz");
            var alternatives = new Dictionary<string, string>
            {
                [targets[0]] = Path.Combine(output, "report.tar (4).gz"),
                [targets[2]] = Path.Combine(output, folder ? @"写真\report.tar (2).gz" : "notes (2)"),
            };
            for (var i = 0; i < names.Length; i++)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(sources[i])!);
                Directory.CreateDirectory(Path.GetDirectoryName(targets[i])!);
                File.WriteAllText(sources[i], $"input {i}");
                if (i != 1) File.WriteAllText(targets[i], $"occupied {i}");
            }
            File.WriteAllText(reserved, "other writer");
            var originals = alternatives.Keys.Append(reserved).ToDictionary(path => path, FileRevision.Read);
            var reviews = 0;
            Task<TransferOperationViewModel[]> Queue(bool accept)
            {
                Task<bool> Choose(EngineConflictReview review)
                {
                    reviews++;
                    Assert.Equal(1, review.NewFiles);
                    Assert.Equal(alternatives.Keys.Order(StringComparer.Ordinal), review.Existing.Order(StringComparer.Ordinal));
                    Assert.Equal(review.Existing.Select(path => alternatives[path]), review.Alternatives);
                    Assert.False(review.KeepBoth);
                    review.KeepBoth = true;
                    return Task.FromResult(accept);
                }
                return folder ? route.EnqueueFolderAsync(manager, input, route.Output, null, Choose)
                    : route.EnqueueAsync(manager, sources, output, false, true, null, Choose);
            }
            Assert.Empty(await Queue(false));
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.All(alternatives.Values, path => Assert.False(File.Exists(path)));
            manager.MaxConcurrentTransfers = 3;
            var rows = await Queue(true);
            Assert.Equal(2, reviews);
            await Task.WhenAll(rows.Select(row => row.CompletionTask)).WaitAsync(ct);
            var receipts = new Dictionary<string, LocalCopyReceipt>();
            for (var i = 0; i < sources.Length; i++)
            {
                var row = Assert.Single(rows, item => item.Sources.Single() == sources[i]);
                Assert.True(row.EngineCopy && !row.Move && row.Status == TransferOperationStatus.Completed, row.ErrorMessage);
                var expected = alternatives.GetValueOrDefault(targets[i], targets[i]);
                Assert.Equal(expected, row.EngineTarget);
                var id = Guid.ParseExact(row.OperationId!, "N");
                var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
                var receipt = Assert.IsType<LocalCopyReceipt>(snapshot.Receipt);
                Assert.True(snapshot.Acknowledged && receipt.UndoEligible && !LocalCopyPilot.IsMove(f.Profile, id, ct));
                Assert.Equal("published", receipt.Reason);
                Assert.Equal(sources[i], receipt.Source);
                Assert.Equal(expected, receipt.Destination);
                Assert.Equal($"input {i}", File.ReadAllText(expected));
                Assert.Equal($"input {i}", File.ReadAllText(sources[i]));
                receipts.Add(sources[i], receipt);
            }
            var copy = receipts[sources[0]];
            var copyId = Guid.ParseExact(copy.OperationId, "N");
            Assert.Equal("undone", (await ApplyHistory(peer.Client, peer.Epoch, copy, HistoryCommand(), 0, "undo", ct)).State);
            Assert.False(File.Exists(copy.Destination));
            Assert.Equal("occupied 0", File.ReadAllText(targets[0]));
            Assert.Equal("input 1", File.ReadAllText(targets[1]));
            Assert.Equal("input 2", File.ReadAllText(alternatives[targets[2]]));
            File.WriteAllText(copy.Destination, "late occupant");
            await Assert.ThrowsAsync<IpcException>(() =>
                ApplyHistory(peer.Client, peer.Epoch, copy, HistoryCommand(), 1, "redo", ct));
            Assert.Equal("late occupant", File.ReadAllText(copy.Destination));
            File.Delete(copy.Destination);
            Assert.Equal("restored", (await ApplyHistory(peer.Client, peer.Epoch, copy, HistoryCommand(), 1, "redo", ct)).State);
            Assert.Equal("input 0", File.ReadAllText(copy.Destination));
            Assert.Equal(copy, await LocalCopyPilot.GetReceiptAsync(peer.Client, f.Profile, copyId, ct));
            Assert.Equal(9, await LocalCopyReplay.CatchUpAsync(peer.Client, f.Profile, 1, ct));
            foreach (var (path, revision) in originals) Assert.Equal(revision, FileRevision.Read(path));
            Assert.Equal("occupied 2", File.ReadAllText(targets[2]));
            Assert.Equal("other writer", File.ReadAllText(reserved));
            f.CheckHistory(3, 3);
        });

    [LocalEngineTheory]
    [InlineData("source")]
    [InlineData("original")]
    [InlineData("free")]
    [InlineData("alternative")]
    public Task ExplorerKeepBothRefusesStaleConsentBeforeAnyTicket(string change) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("page.txt");
            var fresh = f.Input("new.txt");
            var occupied = f.Output("page.txt");
            var alternate = f.Output("page (2).txt");
            File.WriteAllText(source, "source");
            File.WriteAllText(fresh, "fresh");
            File.WriteAllText(occupied, "existing");
            await Assert.ThrowsAnyAsync<IOException>(() => route.EnqueueAsync(manager, [fresh, source], route.Output,
                false, true, null, review =>
                {
                    Assert.Equal(occupied, Assert.Single(review.Existing));
                    Assert.Equal(alternate, Assert.Single(review.Alternatives));
                    review.KeepBoth = true;
                    switch (change)
                    {
                        case "source": File.AppendAllText(source, " changed"); break;
                        case "original": File.AppendAllText(occupied, " changed"); break;
                        case "free": File.Move(occupied, occupied + ".saved"); break;
                        case "alternative": File.WriteAllText(alternate, "late occupant"); break;
                    }
                    return Task.FromResult(true);
                }));
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.False(File.Exists(f.Output("new.txt")));
            Assert.False(File.Exists(f.Output("page (3).txt")));
            if (change == "alternative") Assert.Equal("late occupant", File.ReadAllText(alternate));
            else Assert.False(File.Exists(alternate));
            if (change == "free") Assert.False(File.Exists(occupied));
            Assert.Equal(change == "original" ? "existing changed" : "existing",
                File.ReadAllText(change == "free" ? occupied + ".saved" : occupied));
        });

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerKeepBothNeverChoosesAnotherNameWhenQueuedFilesChange(bool changeOriginal) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("photo.jpg");
            var occupied = f.Output("photo.jpg");
            var alternate = f.Output("photo (2).jpg");
            File.WriteAllText(source, "source");
            File.WriteAllText(occupied, "existing");
            var release = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = manager.EnqueueEngineCopy(f.Input("blocked"), route.Output, (_, _) => release.Task);
            var queued = Assert.Single(await route.EnqueueAsync(manager, [source], route.Output, false, true, null, review =>
            {
                Assert.Equal(alternate, Assert.Single(review.Alternatives));
                review.KeepBoth = true;
                return Task.FromResult(true);
            }));
            Assert.Equal(TransferOperationStatus.Queued, queued.Status);
            if (changeOriginal) File.AppendAllText(occupied, " changed");
            else File.WriteAllText(alternate, "late occupant");
            release.SetResult(TransferOperationStatus.Completed);
            await blocker.CompletionTask.WaitAsync(ct);
            Assert.Equal(TransferOperationStatus.Failed, await queued.CompletionTask.WaitAsync(ct));
            Assert.Null(queued.OperationId);
            Assert.False(queued.CanRetry);
            Assert.Equal("source", File.ReadAllText(source));
            Assert.Equal(changeOriginal ? "existing changed" : "existing", File.ReadAllText(occupied));
            if (changeOriginal) Assert.False(File.Exists(alternate));
            else Assert.Equal("late occupant", File.ReadAllText(alternate));
            Assert.False(File.Exists(f.Output("photo (3).jpg")));
            Assert.Empty(Directory.GetFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
            Assert.Empty((await peer.Client.GetLocalCopyPageAsync(peer.Epoch, 0, 0, 64, ct)).Entries);
        });

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerKeepBothOffersOnlyNamesWithinItsSearchLimit(bool exhausted) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("file.txt");
            File.WriteAllText(source, "input");
            File.WriteAllText(f.Output("file.txt"), "original");
            for (var i = 2; i <= (exhausted ? 100 : 99); ++i)
                File.WriteAllText(f.Output($"file ({i}).txt"), "existing");
            var reviewed = false;
            Assert.Empty(await route.EnqueueAsync(manager, [source], route.Output, false, true, null, review =>
            {
                reviewed = true;
                if (exhausted) Assert.Empty(review.Alternatives);
                else Assert.Equal(f.Output("file (100).txt"), Assert.Single(review.Alternatives));
                return Task.FromResult(false);
            }));
            Assert.True(reviewed);
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.Equal("original", File.ReadAllText(f.Output("file.txt")));
            Assert.False(File.Exists(f.Output("file (101).txt")));
        });

    [LocalCopyServiceTheory]
    [InlineData("source")]
    [InlineData("original")]
    [InlineData("occupied")]
    public async Task ExplorerKeepBothEngineRequiresBothReviewedRevisionsAndTheVacantName(string change)
    {
        var f = new ProfileFixture();
        var source = f.Input("photo.jpg");
        var occupied = f.Output("photo.jpg");
        var alternate = f.Output("photo (2).jpg");
        File.WriteAllText(source, "input");
        File.WriteAllText(occupied, "original");
        var id = LocalCopyPilot.ReserveKeepBoth(f.Profile, source, alternate, FileRevision.Read(source), FileRevision.Read(occupied));
        // Submit through the service directly after reservation. The client
        // preflight cannot be the only check on the authority of the ticket.
        if (change == "occupied") File.WriteAllText(alternate, "rival");
        else
        {
            var path = change == "original" ? occupied : source;
            var replacement = Path.Combine(f.Root, "replacement");
            File.Copy(path, replacement);
            File.SetLastWriteTimeUtc(replacement, File.GetLastWriteTimeUtc(path));
            File.Move(replacement, path, overwrite: true);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        Assert.Equal(0, await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var operation = id.ToString("N");
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalCopyAsync(operation, source, occupied, ct));
            await Assert.ThrowsAsync<IpcException>(() => client.SubmitLocalCopyAsync(operation, source, alternate, ct));
            Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(operation, ct)).State);
            Assert.Equal(0, (await client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
        }, ct, shared: true));
        Assert.Equal("original", File.ReadAllText(occupied));
        Assert.Equal("input", File.ReadAllText(source));
        if (change == "occupied") Assert.Equal("rival", File.ReadAllText(alternate));
        else Assert.False(File.Exists(alternate));
        Assert.False(File.Exists(f.Output("photo (3).jpg")));
        Directory.Delete(f.Root, recursive: true);
    }
}
