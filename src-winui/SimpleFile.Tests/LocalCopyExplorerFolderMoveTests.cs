using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerMoveFolderReviewsEveryPairAndLeavesTheDirectoryTree(bool atLimits) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("books");
            var parent = atLimits ? route.Output : f.Output("shelf");
            var target = Path.Combine(parent, "books");
            var paths = new List<string> { "page.bin", @"写真\page.bin" };
            if (atLimits)
            {
                // Two branches at depth 32, the selected root, and 写真 total 64 folders.
                foreach (var part in new[] { "left", "right" })
                    paths.Add(Path.Combine(string.Join("\\", Enumerable.Repeat(part, 31)), "page.bin"));
                while (paths.Count < ExplorerEngineRoute.SelectionLimit) paths.Add($"book-{paths.Count}.bin");
            }
            var pairs = paths.Select(path => new EngineMoveItem(Path.Combine(source, path), Path.Combine(target, path)))
                .OrderBy(item => item.Source, StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var item in pairs)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(item.Source)!);
                Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
                File.WriteAllText(item.Source, item.Source);
            }
            var hidden = pairs.Single(item => item.Source.EndsWith(@"写真\page.bin", StringComparison.Ordinal));
            File.SetAttributes(hidden.Source, FileAttributes.Hidden | FileAttributes.System);
            var sentinel = Path.Combine(target, "keep.bin");
            File.WriteAllText(sentinel, "unrelated");
            var originals = pairs.ToDictionary(item => item.Source, item => FileRevision.Read(item.Source));
            var confirmations = 0;
            Task<TransferOperationViewModel[]> Move(bool confirmed) =>
                route.EnqueueMoveFolderAsync(manager, source, parent, items =>
                {
                    confirmations++;
                    Assert.Equal(pairs, items);
                    return Task.FromResult(confirmed);
                });
            Assert.Empty(await Move(false));
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            manager.MaxConcurrentTransfers = 4;
            var rows = await Move(true);
            Assert.Equal(2, confirmations);
            Assert.Equal(pairs.Select(item => item.Source), rows.Select(row => row.Sources.Single()));
            await Task.WhenAll(rows.Select(row => row.CompletionTask)).WaitAsync(ct);
            var receipts = new Dictionary<string, LocalCopyReceipt>();
            foreach (var row in rows)
            {
                Assert.True(row.Move && row.EngineCopy && row.Status == TransferOperationStatus.Completed, row.ErrorMessage);
                var id = Guid.ParseExact(row.OperationId!, "N");
                var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
                var receipt = Assert.IsType<LocalCopyReceipt>(snapshot.Receipt);
                Assert.True(snapshot.Acknowledged && receipt.UndoEligible && LocalCopyPilot.IsMove(f.Profile, id, ct));
                Assert.Equal("moved", receipt.Reason);
                Assert.Equal(originals[receipt.Source], receipt.SourceRevision);
                Assert.Contains(new EngineMoveItem(receipt.Source, receipt.Destination), pairs);
                Assert.True(Directory.Exists(Path.GetDirectoryName(receipt.Source)));
                Assert.False(File.Exists(receipt.Source));
                Assert.Equal(receipt.Source, File.ReadAllText(receipt.Destination));
                receipts.Add(receipt.Source, receipt);
            }
            Assert.True(File.GetAttributes(hidden.Destination).HasFlag(FileAttributes.Hidden | FileAttributes.System));
            var undo = receipts[hidden.Source];
            Assert.Equal("undone", (await ApplyHistory(peer.Client, peer.Epoch, undo, HistoryCommand(), 0, "undo", ct)).State);
            Assert.Equal(hidden.Source, File.ReadAllText(hidden.Source));
            Assert.False(File.Exists(hidden.Destination));
            Assert.Equal(f.Input(@"books\page.bin"), File.ReadAllText(Path.Combine(target, "page.bin")));
            Assert.Equal("restored", (await ApplyHistory(peer.Client, peer.Epoch, undo, HistoryCommand(), 1, "redo", ct)).State);
            Assert.Equal(hidden.Source, File.ReadAllText(hidden.Destination));
            Assert.Equal("unrelated", File.ReadAllText(sentinel));
            Assert.Empty(Directory.EnumerateFiles(f.Profile, "*.kept"));
            f.CheckHistory(paths.Count, paths.Count);
        });

    [LocalEngineTheory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("collision")]
    [InlineData("offline")]
    [InlineData("stream")]
    [InlineData("link")]
    [InlineData("hardlink")]
    [InlineData("oversize")]
    public Task ExplorerMoveFolderRefusesUnsupportedTreesWithoutOfferingConsent(string issue) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = Directory.CreateDirectory(f.Input("books")).FullName;
            var branch = Directory.CreateDirectory(f.Input(@"books\chapter")).FullName;
            Directory.CreateDirectory(f.Output("books"));
            var target = f.Output(@"books\chapter");
            var outside = Directory.CreateDirectory(Path.Combine(f.Root, "outside")).FullName;
            if (issue == "link") Directory.CreateSymbolicLink(target, outside);
            else if (issue != "missing") Directory.CreateDirectory(target);
            var first = Path.Combine(source, "first");
            var last = Path.Combine(branch, "last");
            File.WriteAllText(first, "first");
            if (issue != "empty") File.WriteAllText(last, "last");
            if (issue == "collision") File.WriteAllText(Path.Combine(target, "last"), "occupied");
            if (issue == "offline") File.SetAttributes(last, FileAttributes.Offline);
            if (issue == "stream") File.WriteAllText(last + ":notes", "extra");
            if (issue == "hardlink") Assert.True(CreateHardLinkW(Path.Combine(outside, "link"), last, IntPtr.Zero));
            if (issue == "oversize")
                for (var i = 0; i < 31; i++) File.WriteAllText(Path.Combine(source, $"extra-{i}"), "extra");
            var error = await Record.ExceptionAsync(() => route.EnqueueMoveFolderAsync(manager, source, route.Output,
                _ => throw new Xunit.Sdk.XunitException("An unsafe tree must not reach confirmation.")));
            Assert.True(error is IOException or InvalidOperationException or InvalidDataException, error?.ToString());
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.Equal("first", File.ReadAllText(first));
            Assert.False(File.Exists(f.Output(@"books\first")));
            if (issue == "offline") File.SetAttributes(last, FileAttributes.Normal);
            if (issue != "empty") Assert.Equal("last", File.ReadAllText(last));
            if (issue == "collision") Assert.Equal("occupied", File.ReadAllText(Path.Combine(target, "last")));
            if (issue == "missing") Assert.False(Directory.Exists(target));
            if (issue == "link") Assert.Empty(Directory.GetFiles(outside));
        });

    [LocalEngineTheory]
    [InlineData("selection")]
    [InlineData("incoming")]
    [InlineData("occupied")]
    [InlineData("branch")]
    public Task ExplorerMoveFolderRescansBothTreesAfterReview(string change) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("books");
            var chapter = Directory.CreateDirectory(f.Input(@"books\chapter")).FullName;
            var target = Directory.CreateDirectory(f.Output(@"books\chapter")).FullName;
            var file = Path.Combine(chapter, "one");
            File.WriteAllText(file, "original");
            await Assert.ThrowsAsync<IOException>(() => route.EnqueueMoveFolderAsync(manager, source, route.Output, items =>
            {
                Assert.Equal(new EngineMoveItem(file, Path.Combine(target, "one")), Assert.Single(items));
                switch (change)
                {
                    case "incoming": File.WriteAllText(Path.Combine(chapter, "two"), "new"); break;
                    case "occupied": File.WriteAllText(Path.Combine(target, "one"), "occupied"); break;
                    case "branch":
                        // Reattach the exact leaf parent and file under a new tree root.
                        Directory.Move(source, source + "-old");
                        Directory.CreateDirectory(source);
                        Directory.Move(Path.Combine(source + "-old", "chapter"), chapter);
                        break;
                }
                return Task.FromResult(true);
            }, () => change != "selection"));
            await AssertNoExplorerSubmissionAsync(f, manager, peer, ct);
            Assert.Equal("original", File.ReadAllText(file));
            if (change == "occupied") Assert.Equal("occupied", File.ReadAllText(Path.Combine(target, "one")));
            else Assert.Empty(Directory.GetFiles(target));
        });

    [LocalEngineTheory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ExplorerMoveFolderDoesNotResubmitStaleQueuedFilesAsCopies(bool changeParent) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("books");
            var from = Directory.CreateDirectory(f.Input(@"books\chapter")).FullName;
            var to = Directory.CreateDirectory(f.Output(@"books\chapter")).FullName;
            File.WriteAllText(Path.Combine(source, "one"), "one");
            File.WriteAllText(Path.Combine(from, "two"), "two");
            var release = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = manager.EnqueueEngineCopy(f.Input("blocker"), route.Output, (_, _) => release.Task);
            var rows = await route.EnqueueMoveFolderAsync(manager, source, route.Output, _ => Task.FromResult(true));
            Assert.All(rows, row => Assert.True(row.Move && row.Status == TransferOperationStatus.Queued));
            if (changeParent)
            {
                Directory.Move(to, to + "-old");
                Directory.CreateDirectory(to);
            }
            else File.WriteAllText(Path.Combine(to, "two"), "occupied");
            release.SetResult(TransferOperationStatus.Completed);
            await blocker.CompletionTask.WaitAsync(ct);
            await Task.WhenAll(rows.Select(row => row.CompletionTask)).WaitAsync(ct);
            var stale = Assert.Single(rows, row => row.Sources.Single() == Path.Combine(from, "two"));
            Assert.Equal(TransferOperationStatus.Failed, stale.Status);
            Assert.Null(stale.OperationId);
            Assert.False(stale.CanRetry);
            Assert.Equal("two", File.ReadAllText(Path.Combine(from, "two")));
            if (changeParent) Assert.Empty(Directory.GetFiles(to));
            else Assert.Equal("occupied", File.ReadAllText(Path.Combine(to, "two")));
            Assert.False(File.Exists(Path.Combine(source, "one")));
            Assert.Equal("one", File.ReadAllText(f.Output(@"books\one")));
            var completed = Assert.Single(rows, row => row.Status == TransferOperationStatus.Completed);
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, Guid.ParseExact(completed.OperationId!, "N"), ct);
            Assert.Equal("moved", snapshot.Receipt!.Reason);
            f.CheckHistory(1, 1);
        });
}
