using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    private sealed class OnCreation(Action<int> step) : IProgress<int>
    {
        public void Report(int value) => step(value);
    }

    [Fact]
    public void FolderReceiptChecksTheTicketVersionAndTheActualDestinationVolume()
    {
        const string source = @"X:\input\name", local = @"X:\output\name", otherDrive = @"Y:\output\name";
        var same = new TransferParents("1.7.0.4", "1.3.0.7");
        var different = same with { Destination = "2.3.0.7" };
        same.RequireFolderDrives(source, local);
        different.RequireFolderDrives(source, otherDrive);
        Assert.Throws<IOException>(() => same.RequireFolderDrives(source, otherDrive));
        Assert.Throws<IOException>(() => different.RequireFolderDrives(source, local));
        Assert.Throws<IOException>(() => new TransferParents(same.Source, "").RequireFolderDrives(source, local));
        Assert.Throws<IOException>(() => same.RequireFolderDrives(source, ""));

        var proposal = new LocalCopyPilot.Intent(source, otherDrive, true, "fixture",
            different.Source, different.Destination, "1.2.0.4.5.6", 12, null);
        // Existing v11 receipts can still be read without touching either drive.
        var previous = proposal with { Layout = 11, DestinationParent = same.Destination };
        Assert.True(LocalCopyPilot.MatchesFolderReceipt(previous, "1.3.0.7.8.9"));
        const string valid = "2.2.0.7.8.9";
        Assert.True(LocalCopyPilot.MatchesFolderReceipt(proposal, valid));
        foreach (var stamp in new[] { "1.3.0.7.8.9", "2.3.0.7.8.9", "3.2.0.7.8.9", "2.2.1.7.8.9", "2.2.0.7.8.0", null })
            Assert.False(LocalCopyPilot.MatchesFolderReceipt(proposal, stamp));
        Assert.False(LocalCopyPilot.MatchesFolderReceipt(proposal with { Layout = 11 }, valid));
        Assert.False(LocalCopyPilot.MatchesFolderReceipt(proposal with { Layout = 10 }, valid));
        Assert.False(LocalCopyPilot.MatchesFolderReceipt(proposal with { SourceParent = "2.7.0.4" }, valid));
        Assert.False(LocalCopyPilot.MatchesFolderReceipt(proposal with { DestinationParent = "02.3.0.7" }, valid));
    }

    [StagedFact]
    public async Task TreeMoveWaitsForBothDecisionsAndKeepsTheSourceDirectories()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "moving-tree");
        var input = Directory.CreateDirectory(Path.Combine(root, "moving-from")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "moving-to")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(input, "records")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(folder, "sub")).FullName;
        var target = Path.Combine(output, "records");
        var source = Path.Combine(sub, "entry.txt");
        var moved = Path.Combine(target, "sub", "entry.txt");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
        var profile = BackgroundTransfers.Profile;
        using (var route = new ExplorerEngineRoute(BackgroundTransfers.Install, profile, input, output))
        {
            var answers = new List<string>();
            Task<TransferOperationViewModel[]> Move(bool create, bool move, Action? change = null) =>
                route.EnqueueMoveFolderAsync(new(), folder, output, files =>
                {
                    answers.Add("move");
                    var item = Assert.Single(files);
                    Assert.False(item.Verified);
                    Assert.Equal(source, item.Source);
                    Assert.Equal(moved, item.Destination);
                    Assert.False(Directory.Exists(target));
                    change?.Invoke();
                    return Task.FromResult(move);
                }, () => true, new(plan =>
                {
                    answers.Add("folders");
                    Assert.Equal(new[] { target, Path.Combine(target, "sub") }, plan.NewFolders);
                    return Task.FromResult(create);
                }));

            await Assert.ThrowsAsync<InvalidOperationException>(() => Move(true, true));
            Assert.Empty(answers);
            File.WriteAllText(source, "entry");
            Assert.Empty(await Move(false, true));
            Assert.Empty(await Move(true, false));
            await Assert.ThrowsAsync<IOException>(() => Move(true, true, () => File.AppendAllText(source, " changed")));
            Assert.Equal(new[] { "folders", "folders", "move", "folders", "move" }, answers);
            Assert.False(Directory.Exists(target));
            Assert.Equal(0, (await session.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
            var row = Assert.Single(await Move(true, true));
            Assert.Equal(TransferOperationStatus.Completed, await row.CompletionTask.WaitAsync(ct));
            Assert.False(File.Exists(source));
            Assert.True(Directory.Exists(sub));
            Assert.Equal("entry changed", File.ReadAllText(moved));
            var id = Guid.ParseExact(row.OperationId!, "N");
            var receipt = await LocalCopyPilot.GetReceiptAsync(session.Client, profile, id, ct);
            Assert.Equal("moved", receipt.Reason);
            await using var view = new PilotDesktopController(BackgroundTransfers.Install, profile, safeMode: false);
            var current = Assert.Single((await view.RefreshAsync(true, ct)).Copies, copy => copy.Id == id);
            Assert.True(current.UndoEligible);
            await view.ChangeHistoryAsync(current, ct);
            Assert.Equal("entry changed", File.ReadAllText(source));
            Assert.False(File.Exists(moved));
            Assert.True(Directory.Exists(Path.GetDirectoryName(moved)));
        }
        Assert.Equal(2, (await FolderReceiptsAsync(session, ct)).Length);
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }

    [StagedFact]
    public async Task ReviewedTreeCreatesMissingBranchesBeforeFilesAndReplaysEachReceipt()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "trees");
        var input = Directory.CreateDirectory(Path.Combine(root, "tree-input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "tree-output")).FullName;
        var source = Directory.CreateDirectory(Path.Combine(input, "records")).FullName;
        var target = Path.Combine(output, "records");
        var nested = Directory.CreateDirectory(Path.Combine(source, "data")).FullName;
        Directory.CreateDirectory(Path.Combine(nested, "empty"));
        var original = Path.Combine(nested, "hidden.txt");
        File.WriteAllText(original, "hidden content");
        File.SetAttributes(original, FileAttributes.Hidden);
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        var profile = BackgroundTransfers.Profile;
        await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
        using (var route = new ExplorerEngineRoute(BackgroundTransfers.Install, profile, input, output))
        {
            var manager = new TransferManagerViewModel();
            Task<TransferOperationViewModel[]> Copy(EngineFolderRequest plan, Func<bool>? current = null) =>
                route.EnqueueFolderAsync(manager, source, output, null, folders: plan, stillCurrent: current ?? (() => true));

            Assert.Empty(await Copy(new(plan =>
            {
                Assert.Equal(source, plan.Source);
                Assert.Equal(target, plan.Destination);
                Assert.Equal(original, Assert.Single(plan.Sources));
                Assert.Equal(new[] { target, Path.Combine(target, "data"), Path.Combine(target, "data", "empty") },
                    plan.NewFolders);
                return Task.FromResult(false);
            })));
            var active = true;
            await Assert.ThrowsAsync<IOException>(() => Copy(new(_ =>
            {
                active = false;
                return Task.FromResult(true);
            }), () => active));
            await Assert.ThrowsAsync<IOException>(() => Copy(new(_ =>
            {
                File.AppendAllText(original, " changed");
                return Task.FromResult(true);
            })));
            Assert.False(Directory.Exists(target));
            Assert.Equal(0, (await session.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);

            var plan = new EngineFolderRequest(_ => Task.FromResult(true));
            var row = Assert.Single(await Copy(plan));
            Assert.Equal(3, plan.Created);
            Assert.Equal(TransferOperationStatus.Completed, await row.CompletionTask.WaitAsync(ct));
            Assert.Equal(Fingerprint(original), Fingerprint(Path.Combine(target, "data", "hidden.txt")));
            Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(target, "data", "empty")));
            var created = Directory.CreateDirectory(Path.Combine(input, "empty-only")).FullName;
            var empty = new EngineFolderRequest(review =>
            {
                Assert.Empty(review.Sources);
                Assert.Single(review.NewFolders);
                return Task.FromResult(true);
            });
            Assert.Empty(await route.EnqueueFolderAsync(manager, created, output, null, folders: empty,
                stillCurrent: () => true));
            Assert.Equal(1, empty.Created);
            Assert.True(Directory.Exists(Path.Combine(output, "empty-only")));
        }
        var receipts = await FolderReceiptsAsync(session, ct);
        Assert.Equal(4, receipts.Length);
        Assert.True(await BackgroundRuntime.StopAsync(ct));
        await using var reopened = await BackgroundRuntime.OpenAsync(ct, containment);
        Assert.Equal(receipts, await FolderReceiptsAsync(reopened, ct));
        foreach (var receipt in receipts)
        {
            Assert.False(receipt.UndoEligible);
            Assert.True(FileRevision.SameFolder(receipt.Destination, receipt.Revision!));
            var snapshot = await reopened.Client.GetLocalCopySnapshotAsync(receipt.OperationId, ct);
            Assert.True(snapshot.Acknowledged);
        }
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }

    private static async Task<LocalCopyReceipt[]> FolderReceiptsAsync(PilotSession session, CancellationToken ct)
    {
        var page = await session.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct);
        Assert.False(page.HasMore);
        return page.Entries.Select(row => row.Receipt).OfType<LocalCopyReceipt>()
            .Where(receipt => receipt.Reason == "folderCreated").ToArray();
    }

    [StagedFact]
    public async Task FolderReviewRejectsConflictsDriftAndRacingChildrenWithoutAdoption()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "tree-race");
        var input = Directory.CreateDirectory(Path.Combine(root, "race-input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "race-output")).FullName;
        var source = Directory.CreateDirectory(Path.Combine(input, "records")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(output, "records")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "branch", "child"));
        File.WriteAllText(Path.Combine(source, "name.txt"), "input");
        var existing = Path.Combine(target, "name.txt");
        File.WriteAllText(existing, "keep");
        var branch = Path.Combine(target, "branch");
        var unexpected = Path.Combine(branch, "child");
        var sentinel = Path.Combine(unexpected, "sentinel");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
        using (var route = new ExplorerEngineRoute(BackgroundTransfers.Install, BackgroundTransfers.Profile, input, output))
        {
            var manager = new TransferManagerViewModel();
            Task<TransferOperationViewModel[]> Copy(EngineFolderRequest plan, bool agree = true) =>
                route.EnqueueFolderAsync(manager, source, output, null, conflict =>
                {
                    Assert.False(conflict.CanReplace);
                    Assert.Equal(existing, Assert.Single(conflict.Existing));
                    conflict.KeepBoth = true;
                    return Task.FromResult(agree);
                }, plan, () => true);

            Assert.Empty(await Copy(new(_ => Task.FromResult(true)), agree: false));
            Assert.False(Directory.Exists(branch));
            await Assert.ThrowsAsync<IOException>(() => Copy(new(_ =>
            {
                Directory.CreateDirectory(branch);
                return Task.FromResult(true);
            })));
            Assert.Empty(Directory.EnumerateFileSystemEntries(branch));
            Directory.Move(branch, Path.Combine(output, "parked"));
            Assert.Equal(0, (await session.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
            var race = new EngineFolderRequest(_ => Task.FromResult(true), new OnCreation(count =>
            {
                Assert.Equal(1, count);
                Directory.CreateDirectory(unexpected);
                File.WriteAllText(sentinel, "unrelated");
            }));
            await Assert.ThrowsAsync<IOException>(() => Copy(race));
            Assert.Equal(1, race.Created);
            Assert.Empty(manager.Operations);
            Assert.Equal("keep", File.ReadAllText(existing));
            Assert.Equal("unrelated", File.ReadAllText(sentinel));
            Assert.Equal(branch, Assert.Single(await FolderReceiptsAsync(session, ct)).Destination);

            // Only a fresh review can authorize using the now-existing branch.
            Directory.CreateDirectory(Path.Combine(source, "other"));
            var approved = new EngineFolderRequest(_ => Task.FromResult(true));
            var copy = Assert.Single(await Copy(approved));
            Assert.Equal(1, approved.Created);
            Assert.Equal(TransferOperationStatus.Completed, await copy.CompletionTask.WaitAsync(ct));
            Assert.Equal("input", File.ReadAllText(Path.Combine(target, "name (2).txt")));
            Assert.Equal("keep", File.ReadAllText(existing));
            Assert.Equal("unrelated", File.ReadAllText(sentinel));
        }
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }
}
