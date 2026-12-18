using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferQueueStoreTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-queue-").FullName;
    private TransferQueueStore Store => new(_root);
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(SavedTransferState.Review)]
    [InlineData(SavedTransferState.Reviewed)]
    public void APreviousCopyCanResumeWithFreshConflictChecksAndNoSharedHold(SavedTransferState state)
    {
        var source = Path.Combine(_root, "source");
        var destination = Path.Combine(_root, "out");
        var target = Path.Combine(destination, "renamed");
        using (var job = Store.Reserve([source], destination, false,
            [new() { Source = source, Destination = target, Action = "replace", AllowStreamLoss = true }]))
            job.Mark(state, new TransferPolicy { Inplace = true, VerifyContents = true });

        var saved = Assert.Single(Store.Available());
        Assert.True(saved.CanResume);
        using var copy = Store.Claim(saved.Id, saved);
        Assert.Throws<IOException>(() => Store.Claim(saved.Id));
        var item = Assert.Single(copy.ReadResumeItems());
        Assert.Equal(target, item.Destination);
        Assert.Equal("error", item.Action);
        Assert.False(item.AllowStreamLoss);
        Assert.False(copy.Header.Policy!.Inplace);
        Assert.True(copy.Header.Policy!.VerifiesContents);
        copy.Mark(SavedTransferState.Running);
        copy.Forget();
        Assert.False(Directory.Exists(destination));
    }

    [Fact]
    public Task AQueuedJobCanStartWhileAnOldUnconfirmedJobIsStillListed() => FakeUiThread.Run(async () =>
    {
        var owner = Store;
        var destination = Path.Combine(_root, "out");
        using var held = owner.Reserve([Path.Combine(_root, "first")], destination, false);
        held.Mark(SavedTransferState.Review);
        string[] sources = [Path.Combine(_root, "pending")];
        using var queued = owner.Reserve(sources, destination, false);
        var journal = new TransferQueueJournal(Task.FromResult<TransferTicket?>(queued), false,
            write => write, _ => { });
        var writes = 0;
        var row = new TransferManagerViewModel().Enqueue(sources, destination, false, async (operation, _) =>
        {
            await journal.StartingAsync(operation);
            writes++;
            return TransferOperationStatus.Completed;
        });
        await journal.TrackAsync(row, null);
        Assert.Equal(1, writes);
        Assert.Equal(TransferOperationStatus.Completed, row.Status);
        Assert.False(row.InterruptedBeforeStart);
        Assert.Null(row.SavedRetry);
        held.Dispose();
        Assert.Equal(held.Header.Id, Assert.Single(owner.Available()).Id);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task AnUnconfirmedReportDoesNotPersistADestinationLockEvenOnSynchronousFailure(bool immediate) =>
        FakeUiThread.Run(async () =>
        {
            string[] sources = [Path.Combine(_root, "file")];
            var destination = Path.Combine(_root, "destination");
            using var ticket = Store.Reserve(sources, destination, false);
            var warnings = new List<string>();
            var journal = new TransferQueueJournal(Task.FromResult<TransferTicket?>(ticket), false,
                write => write, warnings.Add);
            var continuePass = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var manager = new TransferManagerViewModel();
            var row = manager.Enqueue(sources, destination, false, async (operation, _) =>
            {
                if (!immediate)
                {
                    await journal.StartingAsync(operation);
                    await continuePass.Task;
                }
                operation.NoteKept([new() { Source = sources[0], Destination = Path.Combine(destination, "file"), Bytes = 7 }]);
                operation.FinishWithErrors("Unconfirmed", true, []);
                return TransferOperationStatus.Failed;
            });
            var pending = journal.TrackAsync(row, null);
            continuePass.SetResult();
            await pending;
            Assert.Empty(warnings);
            Assert.Empty(Store.Available());
            Assert.Null(row.SavedRetry);
            Assert.False(row.CanRetry);
            Assert.True(row.CanRemove);
            Assert.True(row.HasUnconfirmedResults);

            // Leave the unconfirmed report open while an independent job uses the same folder.
            var next = manager.Enqueue([Path.Combine(_root, "other")], destination, false,
                (_, _) => Task.FromResult(TransferOperationStatus.Completed));
            await next.CompletionTask.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(TransferOperationStatus.Completed, next.Status);
            Assert.Single(row.KeptFiles);
            Assert.True(manager.Remove(row, out var disposable));
            Assert.Empty(disposable);
            Assert.Empty(Store.Available());
            Assert.False(Directory.Exists(destination));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task OnlyWindowClosureKeepsAnActiveJobForSafeResume(bool closing) => FakeUiThread.Run(async () =>
    {
        var source = Path.Combine(_root, "photo.jpg");
        var destination = Path.Combine(_root, "out");
        var target = Path.Combine(destination, "photo (2).jpg");
        TransferItemRequest[] exact = [new() { Source = source, Destination = target, Action = "replace", AllowStreamLoss = true }];
        using var ticket = Store.Reserve([source], destination, false, exact);
        var warnings = new List<string>();
        var journal = new TransferQueueJournal(Task.FromResult<TransferTicket?>(ticket), false, write => write, warnings.Add);
        var manager = new TransferManagerViewModel();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = manager.Enqueue([source], destination, false, async (operation, token) =>
        {
            await journal.StartingAsync(operation);
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return TransferOperationStatus.Completed;
        });
        var tracking = journal.TrackAsync(row, exact);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        if (closing) manager.Reset();
        else manager.Cancel(row);
        await tracking.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(TransferOperationStatus.Cancelled, row.Status);
        Assert.Empty(warnings);

        if (!closing)
        {
            Assert.Empty(Store.Available());
            return;
        }

        // Opening a saved job to inspect it must never consume or broaden it.
        for (var pass = 0; pass < 2; pass++)
        {
            var saved = Assert.Single(Store.Available());
            Assert.Equal(ticket.Header.Id, saved.Id);
            Assert.Equal(SavedTransferState.Running, saved.State);
            using var resumed = Store.Claim(saved.Id, saved);
            var item = Assert.Single(resumed.ReadResumeItems());
            Assert.Equal(source, item.Source);
            Assert.Equal(target, item.Destination);
            Assert.Equal("error", item.Action);
            Assert.False(item.AllowStreamLoss);
        }
        Assert.False(Directory.Exists(destination));
    });

    [Theory]
    [InlineData(SavedTransferState.Review)]
    [InlineData(SavedTransferState.Reviewed)]
    [InlineData(SavedTransferState.SyncReview)]
    public void LegacyMovesAndSyncPlansCanBeForgottenWithoutReplayingOrDeletingFiles(SavedTransferState state)
    {
        var sync = state == SavedTransferState.SyncReview;
        var source = Path.Combine(_root, "source");
        var folder = Directory.CreateDirectory(Path.Combine(_root, "out")).FullName;
        var destination = Path.Combine(folder, "source");
        File.WriteAllText(source, "original");
        File.WriteAllText(destination, "existing");
        TransferItemRequest[] items = [new() { Source = source, Destination = destination }];
        using (var ticket = Store.Reserve([source], folder, !sync, items, chosen: null, syncReview: sync))
            if (!sync) ticket.Mark(state);

        var saved = Assert.Single(Store.Available());
        Assert.False(saved.CanResume);
        var recovery = new InterruptedTransferContinuation(!sync, folder, [source], items);
        Assert.Null(Store.Match(recovery, Store.Available()));
        using (var ticket = Store.Claim(saved.Id, saved))
        {
            Assert.Throws<IOException>(() => ticket.Mark(SavedTransferState.Running));
            Assert.Throws<IOException>(() => ticket.ReadResumeItems());
            Assert.Equal(destination, Assert.Single(ticket.ReadItems()).Destination);
            ticket.Forget();
        }
        Assert.Empty(Store.Available());
        Assert.Equal("original", File.ReadAllText(source));
        Assert.Equal("existing", File.ReadAllText(destination));
    }

    [Theory]
    [InlineData("PRAGMA user_version=4")]
    [InlineData("UPDATE job SET state=1")]
    [InlineData("PRAGMA user_version=1; UPDATE job SET state=1")]
    [InlineData("ALTER TABLE job RENAME COLUMN checksum TO unused")]
    public void DamagedSyncRecordsNeverBecomeRunnableCopiesOnRepeatedRecovery(string damage)
    {
        var folder = Path.Combine(_root, "out");
        var source = Path.Combine(_root, "source");
        TransferItemRequest[] items = [new() { Source = source, Destination = Path.Combine(folder, "source") }];
        Guid id;
        using (var sync = Store.Reserve([source], folder, false, items, chosen: null, syncReview: true))
            id = sync.Header.Id;
        var path = Path.Combine(_root, "transfer-queue", $"{id:N}.queue");
        using (var db = new LocalDatabase(path)) db.Execute(damage);

        Guid unrelated;
        using (var next = Store.Reserve([Path.Combine(_root, "next")], folder, false))
            unrelated = next.Header.Id;
        for (var pass = 0; pass < 2; pass++)
        {
            var snapshot = Store.Inspect();
            Assert.Equal(1, snapshot.Unreadable);
            Assert.Equal(unrelated, Assert.Single(snapshot.Jobs).Id);
            Assert.Throws<InvalidDataException>(() => Store.Claim(id));
            Assert.True(File.Exists(path));
            Assert.False(Directory.Exists(folder));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetryReclaimsTheSameJobWithSafeTargetsAndPolicyBeforeTheFirstPass(bool move)
    {
        var source = Path.Combine(_root, "a.txt");
        var destination = Path.Combine(_root, "out");
        var renamed = Path.Combine(destination, "a (2).txt");
        var policy = new TransferPolicy { VerifyContents = true, BandwidthMib = 5, Inplace = true };
        TransferItemRequest[] exact =
            [new() { Source = source, Destination = renamed, Action = "replace", AllowStreamLoss = true }];
        SavedTransfer saved;
        using (var ticket = Store.Reserve([source], destination, move, exact, chosen: null, policy))
        {
            saved = ticket.Header;
            Assert.False(saved.Started);
            Assert.Empty(Store.Available());
        }

        Assert.Equal(saved, Assert.Single(Store.Available()));
        using (var retry = Store.Claim(saved.Id, saved))
        {
            Assert.True(retry.Header.Policy!.VerifiesContents);
            Assert.Equal(5, retry.Header.Policy.BandwidthMib);
            Assert.False(retry.Header.Policy.Inplace);
            var item = Assert.Single(retry.ReadItems());
            Assert.Equal(renamed, item.Destination);
            Assert.Equal("error", item.Action);
            Assert.False(item.AllowStreamLoss);
            Assert.Throws<IOException>(() => Store.Claim(saved.Id, saved));
            retry.Forget();
        }

        Assert.Empty(Store.Available());
        Assert.Throws<FileNotFoundException>(() => Store.Claim(saved.Id, saved));
    }

    [Fact]
    public void QueuedAndPausedTransfersSurviveARestartButLiveJobsAreNotOfferedTwice()
    {
        var names = Enumerable.Range(0, 2049).Select(i => $@"D:\Photo album\{i}.jpg").ToArray();
        Guid id;
        using (var ticket = Store.Reserve(names, @"\\nas\Photos", true))
        {
            id = ticket.Header.Id;
            Assert.Empty(Store.Available());
            Assert.Throws<IOException>(() => Store.Claim(id));
            ticket.Mark(SavedTransferState.Paused, new TransferPolicy { Inplace = true, VerifyContents = true });
        }
        var saved = Assert.Single(Store.Available());
        Assert.Equal(id, saved.Id);
        Assert.Equal(SavedTransferState.Paused, saved.State);
        Assert.False(saved.Policy!.Inplace);
        Assert.True(saved.Policy.VerifyContents);
        Assert.True(saved.Move);
        using (var ticket = Store.Claim(id))
        {
            Assert.Equal(names, ticket.ReadItems().Select(i => i.Source));
            var last = Assert.Single(ticket.ReadItems(2048, 20));
            Assert.Equal(@"\\nas\Photos\2048.jpg", last.Destination);
            ticket.Forget();
        }
        Assert.Empty(Store.Available());
        Assert.Throws<FileNotFoundException>(() => Store.Claim(id));
    }

    [Fact]
    public async Task PickerChecksTheSameDirectoryAfterWaitingOrRestarting()
    {
        var target = Directory.CreateDirectory(Path.Combine(_root, "Review")).FullName;
        var actual = await TransferTarget.InspectAsync(target, default);
        string[] sources = [Path.Combine(_root, "input.txt")];
        File.WriteAllText(sources.Single(), "untouched");
        using (var job = Store.Reserve(sources, target, true, null, actual))
            job.Mark(SavedTransferState.Held, new TransferPolicy { VerifyContents = true });
        var saved = Assert.Single(Store.Available());
        using var reopened = Store.Claim(saved.Id, saved);
        Assert.Equal(actual, reopened.Header.ChosenFolder);
        var chosen = reopened.Header.ChosenFolder!;
        File.WriteAllText(Path.Combine(target, "unrelated.txt"), "new");
        await chosen.RequireCurrentAsync(default);
        Directory.Move(target, target + "-old");
        await Assert.ThrowsAsync<IOException>(() => chosen.RequireCurrentAsync(default));
        Directory.CreateDirectory(target);
        if (OperatingSystem.IsWindows()) await Assert.ThrowsAsync<IOException>(() => chosen.RequireCurrentAsync(default));
        Assert.Equal("untouched", File.ReadAllText(sources.Single()));
        Assert.Empty(Directory.EnumerateFileSystemEntries(target));
    }

    [Theory]
    [InlineData("DELETE FROM folder")]
    [InlineData("INSERT INTO folder SELECT * FROM folder")]
    [InlineData("UPDATE folder SET path='other'")]
    [InlineData("UPDATE folder SET resolved='..'")]
    [InlineData("DROP TABLE folder")]
    public async Task MissingOrDamagedFolderRecordsCannotBecomeOrdinaryJobs(string damage)
    {
        var actual = await TransferTarget.InspectAsync(_root, default);
        Guid id;
        using (var job = Store.Reserve([@"D:\report.txt"], _root, false, null, actual)) id = job.Header.Id;
        using (var db = new LocalDatabase(Path.Combine(_root, "transfer-queue", $"{id:N}.queue"))) db.Execute(damage);
        var snapshot = Store.Inspect();
        Assert.Empty(snapshot.Jobs);
        Assert.Equal(1, snapshot.Unreadable);
    }

    [Fact]
    public void InterruptedExactTransfersRetainNamesAndDropDestructiveApprovals()
    {
        string[] sources = [@"E:\a.jpg"];
        TransferItemRequest[] items = [new() { Source = sources[0], Destination = @"D:\art\old\renamed.jpg",
            Action = "replace", AllowStreamLoss = true }];
        using (var ticket = Store.Reserve(sources, @"D:\art", false, items)) ticket.Mark(SavedTransferState.Interrupted);
        var all = Store.Available();
        var id = Assert.Single(all).Id;
        var service = new InterruptedTransferContinuation(false, @"D:\art", sources, items);
        Assert.Equal(id, Store.Match(service, all));
        Assert.Null(Store.Match(service with { Move = true }, all));
        using var claimed = Store.Claim(id);
        var saved = Assert.Single(claimed.ReadItems());
        Assert.Equal("error", saved.Action);
        Assert.False(saved.AllowStreamLoss);
        Assert.Equal(items[0].Destination, saved.Destination);
        Assert.Equal(SavedTransferState.Interrupted, claimed.Header.State);
    }

    [Fact]
    public void FailedStagingCannotExposePartOfAJob()
    {
        string[] sources = [@"E:\one", @"E:\two"];
        TransferItemRequest[] items = [new() { Source = sources[0], Destination = @"D:\art\one" },
            new() { Source = sources[1], Destination = @"D:\art\..\outside" }];
        Assert.Throws<InvalidDataException>(() => Store.Reserve(sources, @"D:\art", false, items));
        Assert.Empty(Store.Available());
    }

    [Fact]
    public void MatchingCannotBroadenRecoveryOrStartAnUnrelatedQueuedJob()
    {
        string[] sources = [@"D:\notes\a", @"D:\notes\b"];
        var items = sources.Select(s => new TransferItemRequest
        {
            Source = s, Destination = @"E:\notes\" + Path.GetFileName(s),
        }).ToArray();
        var service = new InterruptedTransferContinuation(true, @"E:\notes", sources, items);
        Guid id;
        using (var ticket = Store.Reserve(sources, service.Destination, true)) id = ticket.Header.Id;
        Assert.Null(Store.Match(service, Store.Available()));
        using (var ticket = Store.Claim(id)) ticket.Mark(SavedTransferState.Held);
        Assert.False(Assert.Single(Store.Available()).Started);
        Assert.Null(Store.Match(service, Store.Available()));
        using (var ticket = Store.Claim(id)) ticket.Mark(SavedTransferState.Running);
        var list = Store.Available();
        Assert.Equal(id, Store.Match(service, list));
        Assert.Null(Store.Match(service with { Sources = [sources[0]], Items = [items[0]], Ended = true }, list));
        Assert.Null(Store.Match(service with { Items = [items[0], items[0]] }, list));
        var renamed = new TransferItemRequest { Source = sources[1], Destination = @"E:\notes\B" };
        Assert.Null(Store.Match(service with { Items = [items[0], renamed] }, list));
        using (var duplicate = Store.Reserve(sources, service.Destination, true)) duplicate.Mark(SavedTransferState.Paused);
        Assert.Null(Store.Match(service, Store.Available()));
    }

    [Theory]
    [InlineData("UPDATE job SET state=4294967296")]
    [InlineData("UPDATE job SET move=NULL")]
    [InlineData("UPDATE job SET exact=4294967297")]
    [InlineData("INSERT INTO job SELECT * FROM job")]
    [InlineData("PRAGMA user_version=27")]
    public void InvalidJobHeadersAreIsolatedFromOtherJobsAndLiveLeases(string damage)
    {
        using var active = Store.Reserve([@"D:\live.txt"], @"D:\work", false);
        Guid good;
        using (var ticket = Store.Reserve([@"D:\good.txt"], @"D:\work", false)) good = ticket.Header.Id;
        Guid other;
        using (var ticket = Store.Reserve([@"D:\other.txt"], @"D:\work", true)) other = ticket.Header.Id;
        var path = Path.Combine(_root, "transfer-queue", $"{other:N}.queue");
        using (var db = new LocalDatabase(path)) db.Execute(damage);
        var snapshot = Store.Inspect();
        Assert.Equal(1, snapshot.Unreadable);
        Assert.Equal(good, Assert.Single(snapshot.Jobs).Id);
        Assert.Equal(good, Assert.Single(Store.Available()).Id);
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData("DELETE FROM items WHERE position=1")]
    [InlineData("UPDATE items SET position=27 WHERE position=2")]
    [InlineData(@"UPDATE items SET target='D:\work\changed.txt' WHERE position=1")]
    [InlineData(@"UPDATE items SET source='D:\other.txt',target='D:\work\other.txt' WHERE position=0")]
    public void DamagedPathsFailClosedDuringReviewAndResume(string damage)
    {
        Guid id;
        using (var job = Store.Reserve([@"D:\one", @"D:\two", @"D:\three"], @"D:\work", true)) id = job.Header.Id;
        var path = Path.Combine(_root, "transfer-queue", $"{id:N}.queue");
        using (var db = new LocalDatabase(path)) db.Execute(damage);
        using var review = Store.Claim(id);
        Assert.Throws<InvalidDataException>(() => review.ReadItems(0, 50));
        Assert.Throws<InvalidDataException>(() => review.ReadItems());
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData(@"UPDATE items SET source='D:\other\two' WHERE position=1")]
    [InlineData(@"UPDATE items SET source='D:\other', target='D:\work\other' WHERE position=1")]
    public void AValidLookingReplacementOfALaterSourceIsNotResumable(string damage)
    {
        Guid id;
        using (var job = Store.Reserve([@"D:\one", @"D:\two", @"D:\three"], @"D:\work", true)) id = job.Header.Id;
        var path = Path.Combine(_root, "transfer-queue", $"{id:N}.queue");
        using (var db = new LocalDatabase(path)) db.Execute(damage);
        using var ticket = Store.Claim(id);
        Assert.Single(ticket.ReadItems(0, 1));
        Assert.Throws<InvalidDataException>(() => ticket.ReadItems(1, 1));
        Assert.Throws<InvalidDataException>(() => ticket.ReadItems());
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AChangedCopyFlagCannotTurnAQueuedCopyIntoAMove()
    {
        Guid id;
        using (var job = Store.Reserve([@"D:\one", @"D:\two"], @"D:\work", false)) id = job.Header.Id;
        var path = Path.Combine(_root, "transfer-queue", $"{id:N}.queue");
        using (var db = new LocalDatabase(path)) db.Execute("UPDATE job SET move=1");
        var snapshot = Store.Inspect();
        Assert.Empty(snapshot.Jobs);
        Assert.Equal(1, snapshot.Unreadable);
        Assert.Throws<InvalidDataException>(() => Store.Claim(id));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void AChangedExactTargetInsideTheFolderRequiresAReview()
    {
        const string source = @"D:\one";
        TransferItemRequest[] items = [new() { Source = source, Destination = @"D:\work\final", Action = "error" }];
        Guid id;
        using (var job = Store.Reserve([source], @"D:\work", true, items))
        {
            job.Mark(SavedTransferState.Interrupted);
            id = job.Header.Id;
        }
        var path = Path.Combine(_root, "transfer-queue", $"{id:N}.queue");
        using (var db = new LocalDatabase(path)) db.Execute(@"UPDATE items SET target='D:\work\other'");
        using var ticket = Store.Claim(id);
        Assert.Throws<InvalidDataException>(() => ticket.ReadItems());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExistingQueuesWithoutChecksumsKeepTheirFolderAndResumeChecks(bool selectedFolder)
    {
        const string destination = @"D:\work";
        var folder = selectedFolder ? new TransferTarget(destination, destination, "original") : null;
        Guid id;
        using (var ticket = Store.Reserve([@"D:\one", @"D:\two"], destination, false, null, folder)) id = ticket.Header.Id;
        using (var db = new LocalDatabase(Path.Combine(_root, "transfer-queue", $"{id:N}.queue")))
        {
            db.Execute("""
                ALTER TABLE job RENAME TO old_job;
                CREATE TABLE job AS SELECT created,move,destination,total,example,state,exact,policy FROM old_job;
                DROP TABLE old_job;
                ALTER TABLE items RENAME TO old_items;
                CREATE TABLE items(position INTEGER PRIMARY KEY,source TEXT NOT NULL,target TEXT NOT NULL);
                INSERT INTO items SELECT position,source,target FROM old_items;
                DROP TABLE old_items;
                """);
        }

        var saved = Assert.Single(Store.Available());
        using (var ticket = Store.Claim(id, saved))
        {
            Assert.Equal(folder, ticket.Header.ChosenFolder);
            Assert.Equal(@"D:\work\two", Assert.Single(ticket.ReadItems(1, 1)).Destination);
            ticket.Mark(SavedTransferState.Paused, new TransferPolicy { Inplace = true, VerifyContents = true });
        }
        using var resumed = Store.Claim(id);
        Assert.True(resumed.Header.Policy!.VerifyContents);
        Assert.False(resumed.Header.Policy.Inplace);
        Assert.All(resumed.ReadItems(), item => Assert.Equal("error", item.Action));
    }

    [Theory]
    [InlineData("UPDATE folder SET identity='changed'")]
    [InlineData("PRAGMA user_version=1")]
    [InlineData("ALTER TABLE items RENAME COLUMN checksum TO unused")]
    [InlineData("ALTER TABLE job RENAME COLUMN checksum TO unused")]
    public void AChangedFolderOrPartiallyDamagedChecksumSchemaCannotBypassValidation(string damage)
    {
        const string destination = @"D:\work";
        var target = new TransferTarget(destination, destination, "original");
        Guid id;
        using (var job = Store.Reserve([@"D:\one"], destination, false, null, target)) id = job.Header.Id;
        using (var db = new LocalDatabase(Path.Combine(_root, "transfer-queue", $"{id:N}.queue"))) db.Execute(damage);
        var snapshot = Store.Inspect();
        Assert.Empty(snapshot.Jobs);
        Assert.Equal(1, snapshot.Unreadable);
    }

    [Fact]
    public void AReplacedSourceCannotBeMatchedToAnInterruptedServiceRequest()
    {
        const string destination = @"D:\work";
        string[] sources = [@"D:\one", @"D:\two"];
        Guid id;
        using (var job = Store.Reserve(sources, destination, true))
        {
            job.Mark(SavedTransferState.Interrupted);
            id = job.Header.Id;
        }
        var saved = Store.Available();
        using (var db = new LocalDatabase(Path.Combine(_root, "transfer-queue", $"{id:N}.queue")))
            db.Execute(@"UPDATE items SET source='D:\replaced\two' WHERE position=1");
        sources[1] = @"D:\replaced\two";
        var items = sources.Select(path => new TransferItemRequest
        {
            Source = path, Destination = Path.Combine(destination, Path.GetFileName(path)), Action = "error"
        }).ToArray();
        Assert.Null(Store.Match(new InterruptedTransferContinuation(true, destination, sources, items), saved));
    }

    [Theory]
    [InlineData(@"D:\work")]
    [InlineData(@"D:\work2\photo.png")]
    [InlineData(@"D:\work\photos\..\..\other\photo.png")]
    [InlineData(@"D:\work\..\work")]
    [InlineData(@"E:\work\photo.png")]
    public void ExactTargetsMustStayBelowDestinationAfterNormalization(string target)
    {
        const string source = @"R:\photo.png";
        TransferItemRequest[] items = [new() { Source = source, Destination = target, Action = "error" }];
        Assert.Throws<InvalidDataException>(() => Store.Reserve([source], @"D:\work", false, items));
        Assert.Empty(Store.Available());
    }

    [Fact]
    public void ASecondWindowMustReviewAJobAgainIfItsStateChanged()
    {
        using (Store.Reserve([@"D:\file.jpg"], @"D:\work", true)) { }
        var reviewed = Assert.Single(Store.Available());
        using (var active = Store.Claim(reviewed.Id, reviewed))
            active.Mark(SavedTransferState.Interrupted);
        Assert.Throws<IOException>(() => Store.Claim(reviewed.Id, reviewed));
        var updated = Assert.Single(Store.Available());
        using var job = Store.Claim(updated.Id, updated);
        Assert.Equal(SavedTransferState.Interrupted, job.Header.State);
        Assert.True(job.Header.Started);
    }
}
