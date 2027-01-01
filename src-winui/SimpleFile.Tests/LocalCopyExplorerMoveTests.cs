using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(32)]
    [InlineData(65)]
    public Task ExplorerMoveReopensWithTheLatest64OperationsAndTheirUndoActions(int count) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
            var ids = new List<Guid>();
            var files = Enumerable.Range(0, count).Select(i => f.Input($"file-{i:D2}.txt")).ToArray();
            foreach (var source in files) File.WriteAllText(source, source);
            // Run serially to make the durable order predictable.
            manager.MaxConcurrentTransfers = 1;
            foreach (var group in files.Chunk(ExplorerEngineRoute.SelectionLimit))
            {
                var rows = await route.EnqueueMoveAsync(manager, group, route.Output, _ => Task.FromResult(true));
                foreach (var row in rows)
                {
                    Assert.Equal(TransferOperationStatus.Completed, await row.CompletionTask.WaitAsync(ct));
                    ids.Add(Guid.ParseExact(row.OperationId!, "N"));
                }
            }
            Assert.Equal(count * 3, (await peer.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
            await using var desktop = new PilotDesktopController(root, f.Profile, false);
            var view = await desktop.RefreshAsync(true, ct);
            Assert.Equal(ids.AsEnumerable().Reverse().Take(64), view.Copies.Select(c => c.Id));
            Assert.All(view.Copies, c => Assert.True(c.Move && c.UndoEligible));
            var oldest = view.Copies[^1];
            await desktop.ChangeHistoryAsync(oldest, ct);
            var restored = files[ids.IndexOf(oldest.Id)];
            Assert.Equal(restored, File.ReadAllText(restored));
            Assert.True((await desktop.RefreshAsync(true, ct)).Copies[^1].RedoEligible);
        });

    [Fact]
    public async Task ExplorerMoveObserverHasNoCopyControlsOrRetry()
    {
        var id = Guid.NewGuid();
        var snapshot = new LocalCopySnapshot
        {
            Epoch = "current", OperationId = id.ToString("N"), HighWater = 1, State = "accepted",
            Receipt = null, Acknowledged = false, ReceiptCount = 0,
        };
        var move = PilotDesktopController.Present(id, snapshot, "item.txt", null, null, false, false, move: true);
        Assert.Equal("Moving", move.Status);
        Assert.True(move.Active && move.Move);
        Assert.False(move.CanControl || move.CanPauseOrResume || move.UndoEligible || move.RedoEligible);

        var manager = new TransferManagerViewModel();
        var finish = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = manager.ObserveEngineCopy(snapshot.OperationId, @"C:\input\item.txt", @"C:\output\item.txt",
            finish.Task, move: true);
        Assert.True(row.Move && row.Context.Move && row.EngineCopy);
        Assert.Equal("Move item.txt", row.Title);
        Assert.False(row.CanCancel || row.CanPause || row.CanChangeOptions);
        manager.Cancel(row);
        Assert.False(row.CancellationToken.IsCancellationRequested);
        finish.SetResult(TransferOperationStatus.Failed);
        Assert.Equal(TransferOperationStatus.Failed, await row.CompletionTask.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(row.CanRetry);
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerMovePreservesIdentityAndRestoresOnlyToVacantNames(bool nested) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
            var input = nested ? Directory.CreateDirectory(f.Input(@"source\写真")).FullName : route.Input;
            var output = nested ? Directory.CreateDirectory(f.Output(@"album\2026")).FullName : route.Output;
            const string name = "résumé-📁.bin";
            var source = Path.Combine(input, name);
            var target = Path.Combine(output, name);
            File.WriteAllText(source, "the only instance");
            var before = FileRevision.Read(source);
            string Identity(string path)
            {
                using var file = FileRevision.OpenOrdinaryFile(path);
                return FileRevision.ReadIdentity(file);
            }
            var identity = Identity(source);
            Assert.NotEmpty(identity);
            var confirmations = 0;
            var row = Assert.Single(await route.EnqueueMoveAsync(manager, [source], output,
                _ => Task.FromResult(++confirmations == 1)));
            Assert.True(await row.CompletionTask.WaitAsync(ct) == TransferOperationStatus.Completed, row.ErrorMessage);
            Assert.Equal(1, confirmations);
            Assert.True(row.Move && row.EngineCopy);
            Assert.False(row.CanCancel || row.CanPause || row.CanChangeOptions || row.CanRetry);
            Assert.False(File.Exists(source));
            Assert.Equal(identity, Identity(target));
            Assert.Equal("the only instance", File.ReadAllText(target));
            var id = Guid.ParseExact(row.OperationId!, "N");
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
            var receipt = Assert.IsType<LocalCopyReceipt>(snapshot.Receipt);
            Assert.True(snapshot.Acknowledged && receipt.UndoEligible && LocalCopyPilot.IsMove(f.Profile, id, ct));
            Assert.Equal("moved", receipt.Reason);
            Assert.Equal(before, receipt.SourceRevision);
            Assert.Equal(FileRevision.Read(target), receipt.Revision);
            Assert.Null(LocalCopyPilot.UndoCandidate(f.Profile, id, receipt, ct));
            f.CheckHistory(1, 1);

            await using var desktop = new PilotDesktopController(root, f.Profile, false);
            async Task<PilotCopy> ReadAsync() => Assert.Single((await desktop.RefreshAsync(true, ct)).Copies);
            var moved = await ReadAsync();
            Assert.True(moved.Move && moved.UndoEligible && !moved.CanControl);
            Assert.Equal("Moved", moved.Status);
            var original = Assert.IsType<LocalCopyHistory>(moved.History);
            Assert.Equal("moved", original.State);
            Assert.Throws<InvalidDataException>(() =>
                PilotDesktopController.ValidateHistory(snapshot, original with { State = "copied" }));
            if (nested)
            {
                Assert.Contains(@"input\source\写真", moved.Name);
                Assert.Contains(@"output\album\2026", moved.Name);
            }
            File.WriteAllText(source, "new input");
            await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.ChangeHistoryAsync(moved, ct));
            Assert.False((await ReadAsync()).UndoEligible);
            Assert.Equal("new input", File.ReadAllText(source));
            Assert.Equal(identity, Identity(target));
            File.Delete(source);
            await desktop.ChangeHistoryAsync(await ReadAsync(), ct);
            Assert.False(File.Exists(target));
            Assert.Equal(identity, Identity(source));
            Assert.False(File.Exists(Path.Combine(f.Profile, $"undo-{id:N}.kept")));

            // A fresh controller must reconstruct the direction from the
            // ticket and history without resubmitting the original request.
            await using var reopened = new PilotDesktopController(root, f.Profile, false);
            var undone = Assert.Single((await reopened.RefreshAsync(true, ct)).Copies);
            Assert.True(undone.Move && undone.RedoEligible && !undone.UndoEligible);
            Assert.Equal("Move undone", undone.Status);
            File.WriteAllText(target, "new output");
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.ChangeHistoryAsync(undone, ct));
            Assert.Equal("new output", File.ReadAllText(target));
            Assert.Equal(identity, Identity(source));
            File.Delete(target);
            await reopened.ChangeHistoryAsync(undone, ct);
            var redone = await ReadAsync();
            Assert.True(redone.Move && redone.UndoEligible && !redone.RedoEligible);
            Assert.Equal("Move redone", redone.Status);
            Assert.False(File.Exists(source));
            Assert.Equal(identity, Identity(target));
            Assert.Single(Directory.GetFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
            f.CheckHistory(1, 1);
        });

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerMoveRejectsChangedConsentAndOccupiedNamesBeforeReservation(bool changeSource) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("original.bin");
            var target = f.Output("original.bin");
            File.WriteAllText(source, "original");
            Task<TransferOperationViewModel[]> MoveAsync(Func<Task<bool>> confirm) =>
                route.EnqueueMoveAsync(manager, [source], route.Output, _ => confirm());
            Assert.Empty(await MoveAsync(() => Task.FromResult(false)));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                route.EnqueueAsync(manager, [source], route.Output, true, true, null));
            await Assert.ThrowsAsync<IOException>(() => MoveAsync(() =>
            {
                File.WriteAllText(changeSource ? source : target, "new occupant");
                return Task.FromResult(true);
            }));
            if (changeSource) File.WriteAllText(target, "new occupant");
            await Assert.ThrowsAsync<IOException>(() => MoveAsync(() =>
                throw new InvalidOperationException("An occupied move must not offer a skip or replace decision.")));
            Assert.Equal(changeSource ? "new occupant" : "original", File.ReadAllText(source));
            Assert.Equal("new occupant", File.ReadAllText(target));
            Assert.Empty(manager.Operations);
            Assert.Empty(Directory.GetFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
            Assert.Empty((await peer.Client.GetLocalCopyPageAsync(peer.Epoch, 0, 0, 64, ct)).Entries);
        });

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerMoveReviewsTheWholeSelectionThenRechecksEachQueuedFile(bool changeParent) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var input = Directory.CreateDirectory(f.Input("selected")).FullName;
            var output = Directory.CreateDirectory(f.Output("target")).FullName;
            var files = Enumerable.Range(0, ExplorerEngineRoute.SelectionLimit)
                .Select(i => Path.Combine(input, $"写真-{i:D2}.txt")).ToArray();
            string Target(int i) => Path.Combine(output, Path.GetFileName(files[i]));
            var queue = Path.Combine(f.Profile, "transfer-queue");
            foreach (var path in files) File.WriteAllText(path, path);
            Task<TransferOperationViewModel[]> Reject(params string[] paths) =>
                route.EnqueueMoveAsync(manager, paths, output, _ => throw new InvalidDataException("Unexpected review."));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Reject());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Reject(files[0], files[0]));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Reject(files[0], f.Input("different-parent.txt")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Reject([.. files, Path.Combine(input, "extra")]));
            await Assert.ThrowsAsync<IOException>(() => Reject(files[0], Directory.CreateDirectory(Path.Combine(input, "folder")).FullName));
            File.WriteAllText(Target(1), "rival");
            await Assert.ThrowsAsync<IOException>(() => Reject(files[0], files[1]));
            Assert.Equal("rival", File.ReadAllText(Target(1)));
            File.Delete(Target(1));
            Assert.Empty(await route.EnqueueMoveAsync(manager, files, output, entries =>
            {
                Assert.Equal(files.Select((path, i) => new EngineMoveItem(path, Target(i))), entries);
                return Task.FromResult(false);
            }));
            await Assert.ThrowsAsync<IOException>(() => route.EnqueueMoveAsync(manager, files, output, _ =>
            {
                File.AppendAllText(files[^1], " changed during review");
                return Task.FromResult(true);
            }));
            Assert.Empty(Directory.GetFiles(queue, "*.queue"));
            Assert.Empty(manager.Operations);
            Assert.All(files, path => Assert.True(File.Exists(path)));

            var release = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = manager.EnqueueEngineCopy(f.Input("blocked"), output, (_, _) => release.Task);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Reject(files));
            var selected = files[..5];
            var confirmations = 0;
            var rows = await route.EnqueueMoveAsync(manager, selected, output, entries =>
            {
                confirmations++;
                selected[0] = files[^1];
                Assert.Equal(files[..5].Select((path, i) => new EngineMoveItem(path, Target(i))), entries);
                return Task.FromResult(true);
            });
            Assert.Equal(1, confirmations);
            Assert.Equal(files[..5], rows.Select(row => row.Sources.Single()));
            Assert.All(rows, row => Assert.True(row.Move && row.EngineCopy && row.Status == TransferOperationStatus.Queued));
            manager.Cancel(rows[4]);
            if (changeParent)
            {
                Directory.Move(output, output + "-old");
                Directory.CreateDirectory(output);
            }
            else
            {
                File.AppendAllText(files[0], " changed after review");
                File.WriteAllText(Target(1), "late rival");
            }
            release.SetResult(TransferOperationStatus.Completed);
            await blocker.CompletionTask.WaitAsync(ct);
            var outcomes = await Task.WhenAll(rows.Select(row => row.CompletionTask)).WaitAsync(ct);
            for (var i = 0; i < rows.Length; i++)
            {
                Assert.False(rows[i].CanRetry);
                if (changeParent || i is 0 or 1 or 4)
                {
                    Assert.Equal(i == 4 ? TransferOperationStatus.Cancelled : TransferOperationStatus.Failed, outcomes[i]);
                    Assert.Null(rows[i].OperationId);
                    Assert.True(File.Exists(files[i]));
                    if (!changeParent && i == 1) Assert.Equal("late rival", File.ReadAllText(Target(1)));
                    else Assert.False(File.Exists(Target(i)));
                    continue;
                }
                Assert.True(outcomes[i] == TransferOperationStatus.Completed, rows[i].ErrorMessage);
                Assert.False(File.Exists(files[i]));
                Assert.Equal(files[i], File.ReadAllText(Target(i)));
                var id = Guid.ParseExact(rows[i].OperationId!, "N");
                var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
                Assert.True(snapshot.Acknowledged && snapshot.Receipt is { Reason: "moved", UndoEligible: true });
                Assert.Equal(files[i], snapshot.Receipt!.Source);
            }
            Assert.Equal(changeParent ? 0 : 2, Directory.GetFiles(queue, "*.queue").Length);
            Assert.True(File.Exists(files[^1]));
            if (!changeParent) f.CheckHistory(2, 2);
        });
}
