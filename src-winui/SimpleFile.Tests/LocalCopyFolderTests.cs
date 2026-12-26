using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private static async Task WithFolderRouteAsync(
        Func<ProfileFixture, ExplorerEngineRoute, TransferManagerViewModel, PilotSession, CancellationToken, Task> exercise)
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_ENGINE_TEST_ROOT")!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        var f = await FrozenAdapterAsync(ct);
        using var job = JobObject.CreateKillOnCloseOnly();
        using var supervisor = await PilotRuntime.StartAsync(root, f.Profile, ct, job);
        await PilotRuntime.WaitForSupervisorAsync(root, f.Profile, supervisor, ct);
        await using (var peer = await PilotRuntime.ConnectAsync(root, f.Profile, ct))
        {
            var frozen = await peer.Client.GetLocalCopyAdmissionAsync(ct);
            var open = await peer.Client.SetLocalCopyAdmissionAsync(peer.Epoch, Guid.NewGuid().ToString("N"),
                frozen.Version, false, ct);
            using var recovery = Process.GetCurrentProcess();
            PilotUiLifetime.RecordLaunch(f.Profile, recovery);
            using var route = new ExplorerEngineRoute(root, f.Profile);
            var manager = new TransferManagerViewModel { MaxConcurrentTransfers = 1 };
            await exercise(f, route, manager, peer, ct);
            var closed = await peer.Client.SetLocalCopyAdmissionAsync(peer.Epoch, Guid.NewGuid().ToString("N"),
                open.Version, true, ct);
            Assert.True(closed.Frozen && closed.Drained);
            await peer.Client.ShutdownAsync(ct);
        }
        await supervisor.WaitForExitAsync(ct);
        Assert.Equal(0, supervisor.ExitCode);
        Directory.Delete(f.Root, true);
    }

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerFolderProjectsIndependentReceiptsAndHistory(bool atLimits) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = f.Input("books");
            var parent = atLimits ? route.Output : f.Output("archive");
            var target = Path.Combine(parent, "books");
            // The same leaf, including case aliases, is independent in different folders.
            var relative = new List<string> { "empty.txt", "PAGE.bin", @"写真\page.bin" };
            if (atLimits)
            {
                // The root, 写真, and two branches of 31 directories total 64.
                // Both branches end 32 levels below the input and output roots.
                foreach (var name in new[] { "left", "right" })
                    relative.Add(Path.Combine(string.Join("\\", Enumerable.Repeat(name, 31)), "page.bin"));
                for (var i = relative.Count; i < 32; i++) relative.Add($"item-{i:D2}.txt");
            }
            foreach (var path in relative)
            {
                var file = Path.Combine(source, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(target, path))!);
                File.WriteAllText(file, path == "empty.txt" ? "" : path);
            }
            var sentinel = Path.Combine(target, "unrelated");
            File.WriteAllText(sentinel, "keep");
            var choice = await TransferTarget.InspectAsync(parent, ct);
            manager.MaxConcurrentTransfers = 4;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                route.EnqueueFolderAsync(manager, route.Input, parent, choice));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                route.EnqueueFolderAsync(manager, Path.Combine(source, "..", "books"), parent, choice));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                route.EnqueueFolderAsync(manager, source, target, choice));
            Assert.Empty(manager.Operations);
            var rows = await route.EnqueueFolderAsync(manager, source, parent, choice);
            Assert.Equal(relative.Count, rows.Length);
            await Task.WhenAll(rows.Select(row => row.CompletionTask)).WaitAsync(ct);
            var receipts = new Dictionary<string, LocalCopyReceipt>();
            foreach (var row in rows)
            {
                Assert.True(row.Status == TransferOperationStatus.Completed, row.ErrorMessage);
                var path = Path.GetRelativePath(source, Assert.Single(row.Sources));
                Assert.Contains(path, relative);
                var id = Guid.ParseExact(row.OperationId!, "N");
                var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
                var receipt = Assert.IsType<LocalCopyReceipt>(snapshot.Receipt);
                Assert.True(snapshot.Acknowledged && receipt.UndoEligible);
                Assert.Equal(Path.Combine(target, path), receipt.Destination);
                Assert.Equal(Hash(Path.Combine(source, path)), Hash(receipt.Destination));
                receipts.Add(path, receipt);
            }
            Assert.Equal(rows.Length, rows.Select(row => row.OperationId).Distinct().Count());
            f.CheckHistory(rows.Length, rows.Length);
            var page = receipts[@"写真\page.bin"];
            Assert.Equal("undone", (await ApplyHistory(peer.Client, peer.Epoch, page, HistoryCommand(), 0, "undo", ct)).State);
            Assert.False(File.Exists(page.Destination));
            Assert.True(Directory.Exists(Path.GetDirectoryName(page.Destination)));
            Assert.True(File.Exists(receipts["empty.txt"].Destination));
            Assert.Equal("PAGE.bin", File.ReadAllText(receipts["PAGE.bin"].Destination));
            Assert.Equal("restored", (await ApplyHistory(peer.Client, peer.Epoch, page, HistoryCommand(), 1, "redo", ct)).State);
            Assert.Equal(Hash(Path.Combine(source, @"写真\page.bin")), Hash(page.Destination));
            Assert.Equal("keep", File.ReadAllText(sentinel));
        });

    [LocalEngineTheory]
    [InlineData(0)]
    [InlineData(65537)]
    public Task ExplorerFolderKeepsLongUnicodePathsThroughReceiptAndUndoRedo(int bytes) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            // Even the selected folder and destination parent exceed MAX_PATH.
            // The longest branch is 29 components below its workspace root.
            var prefix = string.Join("\\", Enumerable.Repeat("données-資料-📁-décembre", 16));
            var nested = string.Join("\\", Enumerable.Repeat("édition-🌿-写真-2026", 12));
            var sourceFolder = f.Input(Path.Combine(prefix, "選択"));
            var parent = f.Output(prefix);
            var targetFolder = Path.Combine(parent, "選択");
            var from = Directory.CreateDirectory(Path.Combine(sourceFolder, nested)).FullName;
            var to = Directory.CreateDirectory(Path.Combine(targetFolder, nested)).FullName;
            const string name = "résumé-図書-📚.bin";
            var source = Path.Combine(from, name);
            var target = Path.Combine(to, name);
            Assert.True(sourceFolder.Length > 350 && parent.Length > 350);
            Assert.True(source.Length > 520 && target.Length > 520);
            var contents = new byte[bytes];
            new Random(7043).NextBytes(contents);
            File.WriteAllBytes(source, contents);
            var sentinel = Path.Combine(targetFolder, name);
            File.WriteAllText(sentinel, "do not flatten");

            var choice = await TransferTarget.InspectAsync(parent, ct);
            var row = Assert.Single(await route.EnqueueFolderAsync(manager, sourceFolder, parent, choice));
            Assert.True(await row.CompletionTask.WaitAsync(ct) == TransferOperationStatus.Completed, row.ErrorMessage);
            Assert.Equal(source, Assert.Single(row.Sources));
            Assert.Equal(to, row.Destination);
            var id = Guid.ParseExact(row.OperationId!, "N");
            var snapshot = await LocalCopyPilot.ReadSnapshotAsync(peer.Client, f.Profile, id, ct);
            var receipt = Assert.IsType<LocalCopyReceipt>(snapshot.Receipt);
            Assert.True(snapshot.Acknowledged && receipt.UndoEligible);
            Assert.Equal("completed", receipt.Status);
            Assert.Equal(source, receipt.Source);
            Assert.Equal(target, receipt.Destination);
            Assert.Equal(FileRevision.Read(source), receipt.SourceRevision);
            Assert.Equal(FileRevision.Read(target), receipt.Revision);
            Assert.Equal(contents, File.ReadAllBytes(target));

            var undone = await ApplyHistory(peer.Client, peer.Epoch, receipt, HistoryCommand(), 0, "undo", ct);
            Assert.Equal("undone", undone.State);
            Assert.Empty(Directory.EnumerateFileSystemEntries(to));
            var kept = Path.Combine(f.Profile, $"undo-{id:N}.kept");
            // Reusing the spelling of the long destination cannot redirect Redo.
            Directory.Move(to, to + ".saved");
            Directory.CreateDirectory(to);
            Task<LocalCopyHistory> Redo() =>
                ApplyHistory(peer.Client, peer.Epoch, receipt, HistoryCommand(), undone.Version, "redo", ct);
            await Assert.ThrowsAsync<IpcException>(Redo);
            Assert.Empty(Directory.EnumerateFileSystemEntries(to));
            Assert.Equal(contents, File.ReadAllBytes(kept));
            Directory.Delete(to);
            Directory.Move(to + ".saved", to);
            Assert.Equal("restored", (await Redo()).State);
            Assert.Equal(contents, File.ReadAllBytes(target));
            Assert.Equal(contents, File.ReadAllBytes(source));
            Assert.Equal("do not flatten", File.ReadAllText(sentinel));
            f.CheckHistory(1, 1);
        });

    [LocalEngineTheory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("conflict")]
    [InlineData("stream")]
    [InlineData("linked-source")]
    [InlineData("linked-target")]
    [InlineData("files")]
    [InlineData("folders")]
    [InlineData("depth")]
    public Task ExplorerFolderRejectsTheEntireSelectionBeforeAnyTicket(string problem) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = Directory.CreateDirectory(f.Input("books")).FullName;
            var target = Directory.CreateDirectory(f.Output("books")).FullName;
            var first = Path.Combine(source, "first.txt");
            File.WriteAllText(first, "keep");
            var branch = Path.Combine(source, "branch");
            var output = Path.Combine(target, "branch");
            var outside = Directory.CreateDirectory(Path.Combine(f.Root, "outside")).FullName;
            if (problem == "linked-source") Directory.CreateSymbolicLink(branch, outside);
            else Directory.CreateDirectory(branch);
            if (problem == "linked-target") Directory.CreateSymbolicLink(output, outside);
            else if (problem != "missing") Directory.CreateDirectory(output);
            var last = Path.Combine(branch, "last.txt");
            if (problem != "empty") File.WriteAllText(last, "second");
            if (problem == "stream") File.WriteAllText(last + ":private", "stream");
            if (problem == "conflict") File.WriteAllText(Path.Combine(output, "last.txt"), "sentinel");
            if (problem == "files")
                for (var i = 0; i < 31; i++) File.WriteAllText(Path.Combine(source, $"extra-{i}"), "extra");
            if (problem is "folders" or "depth")
            {
                // The existing two directories plus 31 + 31 + 1 exceed the 64-folder limit.
                var depth = problem == "folders" ? 31 : 32;
                foreach (var name in problem == "folders" ? new[] { "a", "b", "c" } : new[] { "a" })
                {
                    var suffix = string.Join("\\", Enumerable.Repeat(name, name == "c" ? 1 : depth));
                    var leaf = Directory.CreateDirectory(Path.Combine(source, suffix)).FullName;
                    Directory.CreateDirectory(Path.Combine(target, suffix));
                    File.WriteAllText(Path.Combine(leaf, name + ".txt"), name);
                }
            }

            var error = await Record.ExceptionAsync(() => route.EnqueueFolderAsync(manager, source, route.Output, null));
            Assert.True(error is IOException or InvalidOperationException or InvalidDataException,
                $"Expected preflight refusal for {problem}. {error}");
            Assert.Empty(manager.Operations);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
            Assert.Equal(0, (await peer.Client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
            Assert.Equal("keep", File.ReadAllText(first));
            Assert.False(File.Exists(Path.Combine(target, "first.txt")));
            if (problem == "missing") Assert.False(Directory.Exists(output));
            if (problem == "stream") Assert.Equal("stream", File.ReadAllText(last + ":private"));
            if (problem == "conflict") Assert.Equal("sentinel", File.ReadAllText(Path.Combine(output, "last.txt")));
            if (problem == "linked-target") Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
            if (problem == "linked-source") Assert.Equal("second", File.ReadAllText(Path.Combine(outside, "last.txt")));
        });

    [LocalEngineTheory]
    [InlineData(false)]
    [InlineData(true)]
    public Task ExplorerFolderRevalidatesQueuedBranchesIndependently(bool replaceSource) =>
        WithFolderRouteAsync(async (f, route, manager, peer, ct) =>
        {
            var source = Directory.CreateDirectory(f.Input(@"books\chapter")).FullName;
            var target = Directory.CreateDirectory(f.Output(@"books\chapter")).FullName;
            File.WriteAllText(Path.Combine(source, "page.txt"), "page");
            File.WriteAllText(f.Input(@"books\cover.txt"), "cover");
            var release = new TaskCompletionSource<TransferOperationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blocker = manager.EnqueueEngineCopy(f.Input("blocked"), route.Output, (_, _) => release.Task);
            var rows = await route.EnqueueFolderAsync(manager, f.Input("books"), route.Output, null);
            Assert.Equal(2, rows.Length);
            Assert.All(rows, row => Assert.Equal(TransferOperationStatus.Queued, row.Status));
            var branch = replaceSource ? source : target;
            Directory.Move(branch, branch + ".original");
            Directory.CreateDirectory(branch);
            if (replaceSource) File.WriteAllText(Path.Combine(branch, "page.txt"), "page");
            release.SetResult(TransferOperationStatus.Completed);
            await blocker.CompletionTask.WaitAsync(ct);
            await Task.WhenAll(rows.Select(row => row.CompletionTask)).WaitAsync(ct);
            var stale = Assert.Single(rows, row => row.Sources.Single() == Path.Combine(source, "page.txt"));
            Assert.Equal(TransferOperationStatus.Failed, stale.Status);
            Assert.Null(stale.OperationId);
            Assert.Empty(Directory.EnumerateFileSystemEntries(target));
            Assert.True(File.Exists(Path.Combine(source, "page.txt")));
            Assert.Equal("cover", File.ReadAllText(f.Output(@"books\cover.txt")));
            Assert.Single(Directory.EnumerateFiles(Path.Combine(f.Profile, "transfer-queue"), "*.queue"));
            f.CheckHistory(1, 1);
        });
}
