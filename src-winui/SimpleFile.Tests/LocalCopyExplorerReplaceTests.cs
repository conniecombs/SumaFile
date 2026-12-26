using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerReplaceRequiresConsentAndPreservesBothVersionsAcrossHistory(bool nested) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var input = nested ? Directory.CreateDirectory(f.Input(@"first\写真")).FullName : route.Input;
            var output = nested ? Directory.CreateDirectory(f.Output(@"second\photos")).FullName : route.Output;
            var source = Path.Combine(input, "notes.txt");
            var target = Path.Combine(output, "notes.txt");
            File.WriteAllText(source, "incoming");
            File.WriteAllText(target, "original");
            var incoming = FileRevision.Read(source);
            var original = FileRevision.Read(target);
            Task<TransferOperationViewModel[]> Queue(bool accept) =>
                route.EnqueueAsync(manager, [source], output, false, true, null, async review =>
                {
                    Assert.True(review.CanReplace);
                    Assert.Equal(source, review.ReplaceSource);
                    Assert.Equal(target, Assert.Single(review.Existing));
                    Assert.False(review.Replace || review.KeepBoth);
                    await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
                    review.Replace = true;
                    return accept;
                });

            Assert.Empty(await Queue(false));
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.Equal(original, FileRevision.Read(target));
            var row = Assert.Single(await Queue(true));
            Assert.True(await row.CompletionTask.WaitAsync(ct) == TransferOperationStatus.Completed, row.ErrorMessage);
            Assert.True(row.EngineCopy && !row.Move && !row.CanRetry);
            var id = Guid.ParseExact(row.OperationId!, "N");
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
            var receipt = Assert.IsType<LocalCopyReceipt>(snapshot.Receipt);
            Assert.True(snapshot.Acknowledged && receipt.UndoEligible && LocalCopyPilot.IsReplacement(f.Profile, id, ct));
            Assert.Equal("published", receipt.Reason);
            Assert.Equal(target, receipt.Destination);
            Assert.Null(LocalCopyPilot.UndoCandidate(f.Profile, id, receipt, ct));
            Assert.Equal("incoming", File.ReadAllText(target));
            var retained = Path.Combine(f.Profile, $"replace-{id:N}.kept");
            Assert.True(LocalCopyPilot.SameMovedFile(original, FileRevision.Read(retained)));
            Assert.Equal("original", File.ReadAllText(retained));

            var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
            await using var desktop = new PilotDesktopController(root, f.Profile, false);
            async Task<PilotCopy> ReadAsync() => Assert.Single((await desktop.RefreshAsync(true, ct)).Copies);
            var replaced = await ReadAsync();
            Assert.True(replaced.Replace && replaced.UndoEligible && !replaced.Move && !replaced.RedoEligible);
            Assert.Equal("Replaced", replaced.Status);
            await desktop.ChangeHistoryAsync(replaced, ct);
            Assert.Equal("original", File.ReadAllText(target));
            Assert.False(File.Exists(retained));
            Assert.Equal("incoming", File.ReadAllText(Path.Combine(f.Profile, $"undo-{id:N}.kept")));
            var undone = await ReadAsync();
            Assert.True(undone.Replace && undone.RedoEligible && !undone.UndoEligible);
            Assert.Equal("Replacement undone", undone.Status);
            await desktop.ChangeHistoryAsync(undone, ct);
            var redone = await ReadAsync();
            Assert.Equal("Replacement redone", redone.Status);
            Assert.Equal("incoming", File.ReadAllText(target));
            Assert.Equal("original", File.ReadAllText(retained));
            Assert.Equal(incoming, FileRevision.Read(source));
            Assert.Single(Directory.GetFiles(output));

            File.WriteAllText(nested ? retained : source, "changed");
            await Assert.ThrowsAsync<InvalidOperationException>(() => desktop.ChangeHistoryAsync(redone, ct));
            Assert.False((await ReadAsync()).UndoEligible);
            Assert.Equal("incoming", File.ReadAllText(target));
            f.CheckHistory(1, 1);
        });

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerSingleCollisionWithNoReplacementChoiceStillSkips(bool linked) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("notes.txt");
            var target = f.Output("notes.txt");
            File.WriteAllText(source, "incoming");
            File.WriteAllText(target, "original");
            if (linked) Assert.True(CreateHardLinkW(f.Input("alias"), source, IntPtr.Zero));
            var before = FileRevision.Read(target);
            var row = Assert.Single(await route.EnqueueAsync(manager, [source], route.Output, false, true, null, review =>
            {
                Assert.Equal(!linked, review.CanReplace);
                Assert.False(review.Replace || review.KeepBoth);
                return Task.FromResult(true);
            }));
            Assert.Equal(TransferOperationStatus.Skipped, await row.CompletionTask.WaitAsync(ct));
            var id = Guid.ParseExact(row.OperationId!, "N");
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
            Assert.Equal("destinationExists", snapshot.Receipt?.Reason);
            Assert.False(LocalCopyPilot.IsReplacement(f.Profile, id, ct));
            Assert.Equal(before, FileRevision.Read(target));
            Assert.Empty(Directory.GetFiles(f.Profile, "replace-*.kept"));
        });

    [LocalEngineTheory]
    [InlineData("input")]
    [InlineData("output")]
    [InlineData("selection")]
    public Task ExplorerReplaceRefusesStaleConsentBeforeReservation(string changed) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("page.txt");
            var target = f.Output("page.txt");
            File.WriteAllText(source, "incoming");
            File.WriteAllText(target, "original");
            await Assert.ThrowsAsync<IOException>(() => route.EnqueueAsync(manager, [source], route.Output, false, true,
                null, review =>
                {
                    Assert.True(review.CanReplace);
                    review.Replace = true;
                    if (changed != "selection") File.WriteAllText(changed == "input" ? source : target, "later");
                    return Task.FromResult(true);
                }, () => changed != "selection"));
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.Equal(changed == "output" ? "later" : "original", File.ReadAllText(target));
        });

    [LocalEngineTheory]
    [InlineData("folder")]
    [InlineData("multi")]
    [InlineData("casing")]
    [InlineData("both")]
    public Task ExplorerRefusesUnauthorizedOrConflictingReplaceChoices(string scenario) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var folder = scenario == "folder";
            var input = folder ? Directory.CreateDirectory(f.Input("books")).FullName : route.Input;
            var output = folder ? Directory.CreateDirectory(f.Output("books")).FullName : route.Output;
            var source = Path.Combine(input, "page.txt");
            var target = Path.Combine(output, scenario == "casing" ? "Page.txt" : "page.txt");
            File.WriteAllText(source, "incoming");
            File.WriteAllText(target, "original");
            string[] sources = scenario == "multi" ? [source, f.Input("other.txt")] : [source];
            if (sources.Length > 1) File.WriteAllText(sources[1], "other");
            var reviewed = false;
            Task<bool> Choose(EngineConflictReview review)
            {
                reviewed = true;
                Assert.Equal(scenario == "both", review.CanReplace);
                review.KeepBoth = scenario == "both";
                review.Replace = true;
                return Task.FromResult(true);
            }
            await Assert.ThrowsAsync<InvalidOperationException>(() => folder
                ? route.EnqueueFolderAsync(manager, input, route.Output, null, Choose)
                : route.EnqueueAsync(manager, sources, output, false, true, null, Choose));
            Assert.True(reviewed);
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.Equal("original", File.ReadAllText(target));
            Assert.Single(Directory.GetFiles(output));
        });
}
