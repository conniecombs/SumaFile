using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [StagedFact]
    public async Task ExplorerKeepsMaximumUnicodeNamesThroughCopyMoveAndHistory()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "names-profile");
        var input = Directory.CreateDirectory(Path.Combine(root, "names-input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "names-output")).FullName;
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var profile = BackgroundTransfers.Profile;
        await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
        using (var route = new ExplorerEngineRoute(BackgroundTransfers.Install, profile, input, output))
        {
            await using var view = new PilotDesktopController(BackgroundTransfers.Install, profile, false);
            foreach (var move in new[] { false, true })
            {
                // One NTFS component is measured in UTF-16 code units. The
                // staging suffix cannot fit beside this name without truncation.
                var leaf = string.Concat(Enumerable.Repeat("案🌿", 83)) + (move ? "mé.bin" : "cé.bin");
                var source = Path.Combine(input, leaf);
                var target = Path.Combine(output, leaf);
                Assert.Equal(255, leaf.Length);
                Assert.True(target.Length > 260);
                File.WriteAllText(source, leaf);
                var rows = move
                    ? await route.EnqueueMoveAsync(new(), [source], output, items =>
                    {
                        Assert.Equal(new EngineMoveItem(source, target), Assert.Single(items));
                        return Task.FromResult(true);
                    })
                    : await route.EnqueueAsync(new(), [source], output, false, true, null);
                var row = Assert.Single(rows);
                Assert.True(await row.CompletionTask.WaitAsync(ct) == TransferOperationStatus.Completed, row.ErrorMessage);
                var done = Assert.Single((await view.RefreshAsync(true, ct)).Copies,
                    item => item.Name.Contains(source, StringComparison.Ordinal));
                Assert.True(done.UndoEligible);
                Assert.Equal(move, done.Move);
                Assert.Equal(!move, File.Exists(source));
                Assert.Equal(leaf, File.ReadAllText(target));

                await view.ChangeHistoryAsync(done, ct);
                Assert.False(File.Exists(target));
                Assert.Equal(leaf, File.ReadAllText(source));
                var undo = Assert.Single((await view.RefreshAsync(true, ct)).Copies, item => item.Id == done.Id);
                Assert.True(undo.RedoEligible);
                await view.ChangeHistoryAsync(undo, ct);
                Assert.Equal(!move, File.Exists(source));
                Assert.Equal(leaf, File.ReadAllText(target));
                var result = await LocalCopyPilot.ReadSnapshotAsync(session.Client, profile, done.Id, ct);
                Assert.Equal(1, result.ReceiptCount);
                Assert.True(result.Acknowledged);
                Assert.Equal(target, result.Receipt?.Destination);
            }
            Assert.Equal(2, Directory.GetFileSystemEntries(output).Length);
        }
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }

    [StagedFact]
    public async Task NewStreamsAndHardLinksBlockBothHistoryControlsAndEngineCommands()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "history-aliases");
        var input = Directory.CreateDirectory(Path.Combine(root, "aliases-input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "aliases-output")).FullName;
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var profile = BackgroundTransfers.Profile;
        await using var session = await BackgroundRuntime.OpenAsync(ct, containment);
        await using (var view = new PilotDesktopController(BackgroundTransfers.Install, profile, false))
        {
            foreach (var redo in new[] { false, true })
            foreach (var stream in new[] { false, true })
            {
                var action = redo ? "redo" : "undo";
                var leaf = action + (stream ? ".stream" : ".link");
                var source = Path.Combine(input, leaf);
                var target = Path.Combine(output, leaf);
                File.WriteAllText(source, leaf);
                var id = LocalCopyPilot.ReserveShared(profile, source, target);
                var receipt = await LocalCopyPilot.SubmitAsync(session.Client, profile, id, ct);
                Assert.Equal("published", receipt.Reason);

                async Task<PilotCopy> ReadAsync() =>
                    Assert.Single((await view.RefreshAsync(true, ct)).Copies, row => row.Id == id);
                var shown = await ReadAsync();
                Assert.True(shown.UndoEligible);
                if (redo)
                {
                    await view.ChangeHistoryAsync(shown, ct);
                    shown = await ReadAsync();
                    Assert.True(shown.RedoEligible);
                }

                var kept = LocalCopyScope.RetainedPath(profile, id, target, LocalCopyScope.Retained.Copy);
                var owned = redo ? kept : target;
                var extra = stream ? owned + ":notes" : Path.Combine(output, leaf + ".other");
                if (stream) File.WriteAllText(extra, "independent notes");
                else NtfsTestFile.Link(extra, owned);
                await Assert.ThrowsAsync<InvalidOperationException>(() => view.ChangeHistoryAsync(shown, ct));
                var error = await Assert.ThrowsAsync<IpcException>(() => session.Client.ApplyLocalCopyHistoryAsync(
                    session.Epoch, receipt.OperationId, Guid.NewGuid().ToString("N"), shown.History!.Version,
                    action, receipt.ReceiptId, receipt.IntentDigest, ct));
                Assert.NotEqual(IpcErrorKind.Transport, error.Kind);
                var refreshed = await ReadAsync();
                Assert.False(refreshed.UndoEligible || refreshed.RedoEligible);
                Assert.Equal(shown.History, refreshed.History);
                Assert.False(File.Exists(redo ? target : kept));
                Assert.Equal(leaf, File.ReadAllText(owned));
                Assert.Equal(leaf, File.ReadAllText(source));
                Assert.Equal(stream ? "independent notes" : leaf, File.ReadAllText(extra));
            }
        }
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }
}
