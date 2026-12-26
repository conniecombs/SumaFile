using System.Diagnostics;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData(@"R:\output\second\PAGE.bin")]
    [InlineData(@"R:\output\second\page.bin\third.txt")]
    [InlineData(@"R:\output\second\first")]
    public async Task ExplorerQueueWaitsForMatchingClaimsOnRestoredRows(string target)
    {
        var manager = new TransferManagerViewModel();
        var finish = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = manager.ObserveEngineCopy(Guid.NewGuid().ToString("N"), @"R:\input\first\page.bin",
            @"R:\output\first\page.bin", finish.Task);
        var queued = manager.EnqueueEngineCopy(Path.Combine(@"R:\input\second", Path.GetFileName(target)),
            Path.GetDirectoryName(target)!, (_, _) => Task.FromResult(TransferOperationStatus.Completed));
        Assert.Equal(TransferOperationStatus.Queued, queued.Status);
        var free = manager.EnqueueEngineCopy(@"R:\input\independent.txt", @"R:\output\elsewhere",
            (_, _) => Task.FromResult(TransferOperationStatus.Completed));
        Assert.Equal(TransferOperationStatus.Completed, await free.CompletionTask.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(TransferOperationStatus.Queued, queued.Status);
        finish.SetResult(TransferOperationStatus.Completed);
        await active.CompletionTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(TransferOperationStatus.Completed, await queued.CompletionTask.WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task ExplorerQueueDoesNotDispatchLegacyControlsOrRetriesForAnEngineRow()
    {
        var manager = new TransferManagerViewModel();
        var finish = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        var row = manager.EnqueueEngineCopy(@"C:\input\item.txt", @"C:\output", (_, _) => finish.Task);
        Assert.Equal(TransferOperationStatus.Running, row.Status);
        Assert.False(row.CanCancel || row.CanPause || row.CanChangeOptions);
        manager.Cancel(row);
        Assert.False(row.CancellationToken.IsCancellationRequested);
        Assert.Equal(0, manager.ResetForServiceRestart());
        finish.SetResult(TransferOperationStatus.Failed);
        Assert.Equal(TransferOperationStatus.Failed, await row.CompletionTask);
        Assert.False(row.CanRetry);
    }

    [LocalEngineTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExplorerQueueUsesOnlyTheLiveOwnerAndRejectsFallback(bool occupied, bool nested)
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        var f = new ProfileFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var source = f.Input(nested ? @"A\写真\entry.bin" : "entry.bin");
        var target = f.Output(nested ? @"B\Hold here\entry.bin" : "entry.bin");
        var folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        Directory.CreateDirectory(folder);
        File.WriteAllText(source, "unchanged source");
        if (occupied) File.WriteAllText(target, "sentinel");
        var original = Hash(source);
        await WithServiceAsync(f.Profile, Guid.NewGuid(), null, async client =>
        {
            var state = await client.GetLocalCopyAdmissionAsync(ct);
            await client.SetLocalCopyAdmissionAsync(state.Epoch, Guid.NewGuid().ToString("N"), state.Version, true, ct);
        }, ct, shared: true);

        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using (var peer = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            // A live engine alone cannot stand in for its recovery window.
            Assert.Throws<IOException>(() => new ExplorerEngineRoute(root, f.Profile));
            using var recovery = Process.GetCurrentProcess();
            PilotUiLifetime.RecordLaunch(f.Profile, recovery);
            using var route = new ExplorerEngineRoute(root, f.Profile);
            Assert.Throws<InvalidOperationException>(() => route.HoldFolder(f.Profile));
            using (route.HoldFolder(folder))
                Assert.Throws<IOException>(() => Directory.Move(folder, folder + ".moved"));
            var manager = new TransferManagerViewModel();
            async Task<TransferOperationViewModel> CopyAsync() =>
                Assert.Single(await route.EnqueueAsync(manager, [source], folder, false, true, null));
            await Assert.ThrowsAsync<InvalidOperationException>(() => route.EnqueueAsync(manager, [source], folder, true, true, null));
            await Assert.ThrowsAsync<InvalidOperationException>(() => route.EnqueueAsync(manager, [source], folder, false, false, null));
            await Assert.ThrowsAsync<InvalidOperationException>(() => route.EnqueueAsync(manager, [source, source], folder, false, true, null));
            await Assert.ThrowsAsync<InvalidOperationException>(() => route.EnqueueAsync(manager, [target], folder, false, true, null));
            await Assert.ThrowsAsync<InvalidOperationException>(() => route.EnqueueAsync(manager, [source], f.Profile, false, true, null));
            Assert.Empty(manager.Operations);

            var frozen = await peer.Client.GetLocalCopyAdmissionAsync(ct);
            Assert.True(frozen.Frozen);
            if (occupied) await Assert.ThrowsAsync<IOException>(CopyAsync);
            else Assert.Equal(TransferOperationStatus.Failed, await (await CopyAsync()).CompletionTask.WaitAsync(ct));
            var tickets = Path.Combine(f.Profile, "transfer-queue");
            Assert.Empty(Directory.EnumerateFiles(tickets, "*.queue"));
            var open = await peer.Client.SetLocalCopyAdmissionAsync(peer.Epoch, Guid.NewGuid().ToString("N"),
                frozen.Version, false, ct);
            if (occupied)
            {
                await Assert.ThrowsAsync<IOException>(CopyAsync);
                Assert.Empty(manager.Operations);
                Assert.Equal("sentinel", File.ReadAllText(target));
                Assert.Empty(Directory.EnumerateFiles(tickets, "*.queue"));
            }
            else
            {
                var row = await CopyAsync();
                var outcome = await row.CompletionTask.WaitAsync(ct);
                Assert.False(row.CanRetry);
                Assert.True(outcome == TransferOperationStatus.Completed, row.ErrorMessage);
                Assert.Equal(original, Hash(target));
                var id = Guid.ParseExact(row.OperationId!, "N");
                var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
                Assert.True(snapshot.Acknowledged && snapshot.Receipt!.UndoEligible);
                await Assert.ThrowsAsync<IOException>(CopyAsync);
                Assert.Single(Directory.EnumerateFiles(tickets, "*.queue"));
                f.CheckHistory(1, 1);
                await using var desktop = new PilotDesktopController(root, f.Profile, false);
                var entry = Assert.Single((await desktop.RefreshAsync(true, ct)).Copies);
                Assert.Equal(id, entry.Id);
                Assert.True(entry.UndoEligible);
                if (nested)
                {
                    Assert.Contains(@"input\A\写真\entry.bin", entry.Name);
                    Assert.Contains(@"output\B\Hold here\entry.bin", entry.Name);
                    Assert.False(File.Exists(f.Output("entry.bin")));
                }
            }
            Assert.Equal(original, Hash(source));
            var closed = await peer.Client.SetLocalCopyAdmissionAsync(peer.Epoch, Guid.NewGuid().ToString("N"),
                open.Version, true, ct);
            Assert.True(closed.Frozen && closed.Drained);
            await peer.Client.ShutdownAsync(ct);
        }
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplorerSelectionChecksEveryFileBeforeQueueingAndAgainBeforeSubmission(bool changeParent)
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var f = await FrozenAdapterAsync(ct);
        var source = Directory.CreateDirectory(f.Input("source")).FullName;
        var target = Directory.CreateDirectory(f.Output("target")).FullName;
        var files = Enumerable.Range(0, ExplorerEngineRoute.SelectionLimit)
            .Select(i => Path.Combine(source, $"selected-{i:D2}.txt")).ToArray();
        foreach (var path in files) File.WriteAllText(path, Path.GetFileName(path));
        string Output(int index) => Path.Combine(target, Path.GetFileName(files[index]));

        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using (var session = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            var frozen = await session.Client.GetLocalCopyAdmissionAsync(ct);
            var open = await session.Client.SetLocalCopyAdmissionAsync(session.Epoch, Guid.NewGuid().ToString("N"),
                frozen.Version, false, ct);
            using var recovery = Process.GetCurrentProcess();
            PilotUiLifetime.RecordLaunch(f.Profile, recovery);
            using var route = new ExplorerEngineRoute(root, f.Profile);
            var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
            Task<TransferOperationViewModel[]> Queue(params string[] paths) =>
                route.EnqueueAsync(manager, paths, target, false, true, null);
            var first = files[0];
            await Assert.ThrowsAsync<InvalidOperationException>(() => Queue());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Queue(first, first.Replace("selected", "SELECTED")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Queue(first, f.Input("another.txt")));
            await Assert.ThrowsAsync<InvalidOperationException>(() => Queue([.. files, Path.Combine(source, "too-many")]));
            await Assert.ThrowsAsync<IOException>(() => Queue(first, Path.Combine(source, "missing")));
            await Assert.ThrowsAsync<IOException>(() => Queue(first, Directory.CreateDirectory(Path.Combine(source, "sub")).FullName));
            File.WriteAllText(files[^1] + ":private", "preserve this stream");
            await Assert.ThrowsAsync<IOException>(() => Queue(files));
            File.WriteAllText(Output(1), "existing");
            await Assert.ThrowsAsync<IOException>(() => Queue(first, files[1]));
            Assert.Equal("existing", File.ReadAllText(Output(1)));
            File.Delete(Output(1));
            Assert.Empty(manager.Operations);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));

            // Keep the dispatcher busy until the original preflight is stale.
            var release = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = manager.EnqueueEngineCopy(f.Input("blocked"), target, (_, _) => release.Task);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Queue(files));
            var submitted = files[..5];
            var rows = await Queue(submitted);
            submitted[0] = files[^1];
            Assert.All(rows, row => Assert.Equal(TransferOperationStatus.Queued, row.Status));
            Assert.Equal(0, manager.ResetForServiceRestart());
            manager.Cancel(rows[4]);
            if (changeParent)
            {
                Directory.Move(target, target + "-previous");
                Directory.CreateDirectory(target);
            }
            else
            {
                File.AppendAllText(first, " changed");
                File.WriteAllText(Output(1), "rival");
            }
            release.SetResult(TransferOperationStatus.Completed);
            await blocker.CompletionTask.WaitAsync(ct);
            var outcomes = await Task.WhenAll(rows.Select(row => row.CompletionTask)).WaitAsync(ct);
            Assert.Equal(TransferOperationStatus.Cancelled, outcomes[4]);
            var expectedCopies = changeParent ? 0 : 2;
            for (var i = 0; i < 4; i++)
            {
                if (changeParent || i < 2)
                {
                    Assert.Equal(TransferOperationStatus.Failed, outcomes[i]);
                    Assert.Null(rows[i].OperationId);
                }
                else
                {
                    Assert.True(outcomes[i] == TransferOperationStatus.Completed, rows[i].ErrorMessage);
                    Assert.Equal(Hash(files[i]), Hash(Output(i)));
                    var id = Guid.ParseExact(rows[i].OperationId!, "N");
                    var snapshot = await LocalCopyPilot.ReadSnapshotAsync(session.Client, f.Profile, id, ct);
                    Assert.True(snapshot.Acknowledged && snapshot.Receipt!.UndoEligible);
                }
            }
            Assert.All(rows, row => Assert.False(row.CanRetry));
            Assert.Equal(expectedCopies, Directory.GetFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue").Length);
            Assert.Equal("preserve this stream", File.ReadAllText(files[^1] + ":private"));
            if (changeParent) Assert.Empty(Directory.EnumerateFileSystemEntries(target));
            else
            {
                Assert.Equal("rival", File.ReadAllText(Output(1)));
                Assert.False(File.Exists(Output(0)) || File.Exists(Output(4)));
                f.CheckHistory(2, 2);
            }
            var closed = await session.Client.SetLocalCopyAdmissionAsync(session.Epoch, Guid.NewGuid().ToString("N"),
                open.Version, true, ct);
            Assert.True(closed.Frozen && closed.Drained);
            await session.Client.ShutdownAsync(ct);
        }
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
        Directory.Delete(f.Root, true);
    }
}
