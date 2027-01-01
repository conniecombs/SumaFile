using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [StagedFact]
    public async Task HistoryPagesKeepTheOriginalReceiptsWhileNewCopiesFinish()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "history-profile");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var input = Directory.CreateDirectory(Path.Combine(root, "history-input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "history-output")).FullName;
        var profile = BackgroundTransfers.Profile;
        var install = BackgroundTransfers.Install;
        await using var sender = await BackgroundRuntime.OpenAsync(ct, containment);
        await using var view = new PilotDesktopController(install, profile, false);
        var ids = new List<Guid>();
        async Task CopyAsync()
        {
            var name = $"report-{ids.Count}.txt";
            var source = Path.Combine(input, name);
            var target = Path.Combine(output, name);
            File.WriteAllText(source, name);
            var id = LocalCopyPilot.ReserveShared(profile, source, target);
            var result = await sender.Client.SubmitLocalCopyAsync(id.ToString("N"), source, target, ct);
            Assert.Equal("published", result.Reason);
            ids.Add(id);
        }

        const int size = LocalCopyHistoryPage.Size;
        for (var i = 0; i <= size; i++) await CopyAsync();
        var first = await view.RefreshAsync(true, ct);
        Assert.Equal(ids.Skip(1).Reverse(), first.Copies.Select(row => row.Id));
        Assert.True(first.HistoryPage is { Number: 1, HasOlder: true, Pinned: false });
        await view.BrowseHistoryAsync(first.HistoryPage!, HistoryDirection.Older, ct);
        var page = await view.RefreshAsync(true, ct);
        var oldest = Assert.Single(page.Copies);
        Assert.Equal(ids[0], oldest.Id);
        Assert.True(oldest.UndoEligible);
        Assert.True(page.HistoryPage is { Number: 2, HasOlder: false, Pinned: true });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            view.BrowseHistoryAsync(first.HistoryPage!, HistoryDirection.Older, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            view.BrowseHistoryAsync(page.HistoryPage!, HistoryDirection.Older, ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => view.ChangeHistoryAsync(first.Copies[0], ct));

        // A paused copy must remain controllable above a pinned page. Once
        // settled it appears on Latest without moving the older rows.
        await using var peer = await PilotRuntime.ConnectAsync(install, profile, ct);
        var source = Path.Combine(input, "active.bin");
        var target = Path.Combine(output, "active.bin");
        WriteSample(source);
        var active = LocalCopyPilot.ReserveShared(profile, source, target);
        var send = sender.Client.SubmitLocalCopyAsync(active.ToString("N"), source, target, ct);
        await ParkAsync(peer, active.ToString("N"), send, ct);
        var paused = await view.RefreshAsync(false, ct);
        Assert.Equal([active, oldest.Id], paused.Copies.Select(c => c.Id));
        Assert.True(paused.Copies[0].CanPauseOrResume);
        Assert.Equal(page.HistoryPage, paused.HistoryPage);
        await view.ControlAsync(paused.Copies[0], false, ct);
        Assert.Equal("published", (await send.WaitAsync(ct)).Reason);
        Assert.Equal(Fingerprint(source), Fingerprint(target));
        ids.Add(active);
        var anchored = await view.RefreshAsync(false, ct);
        Assert.Equal(oldest.Id, Assert.Single(anchored.Copies).Id);
        Assert.Equal(page.HistoryPage, anchored.HistoryPage);
        await view.ChangeHistoryAsync(oldest, ct);
        var original = Path.Combine(output, "report-0.txt");
        Assert.False(File.Exists(original));
        Assert.Equal("report-1.txt", File.ReadAllText(Path.Combine(output, "report-1.txt")));
        var undone = Assert.Single((await view.RefreshAsync(true, ct)).Copies);
        Assert.True(undone.RedoEligible);
        await view.ChangeHistoryAsync(undone, ct);
        Assert.Equal("report-0.txt", File.ReadAllText(original));

        await view.BrowseHistoryAsync(page.HistoryPage!, HistoryDirection.Newer, ct);
        var pinned = await view.RefreshAsync(true, ct);
        Assert.Equal(first.Copies.Select(c => c.Id), pinned.Copies.Select(c => c.Id));
        await view.BrowseHistoryAsync(pinned.HistoryPage!, HistoryDirection.Latest, ct);
        var current = await view.RefreshAsync(true, ct);
        Assert.Equal(ids.Skip(2).Reverse(), current.Copies.Select(c => c.Id));
        var snapshot = await LocalCopyPilot.ReadSnapshotAsync(sender.Client, profile, oldest.Id, ct);
        Assert.Equal(1, snapshot.ReceiptCount);
        Assert.True(snapshot.Acknowledged);
        await CheckReattachmentAsync(install, profile, oldest.Id, ct);

        if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_DESKTOP_SMOKE") == "1")
        {
            using var window = await LaunchWindowAsync(install, input, output, WindowProbe.HistoryPages, containment, ct);
            Assert.True(window.CloseMainWindow());
            await window.WaitForExitAsync(ct);
            Assert.Equal(0, window.ExitCode);
            Checked("desktop history");
        }
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }

    private static async Task CheckReattachmentAsync(string install, string profile, Guid oldest, CancellationToken ct)
    {
        // The first receipt is no longer visible. Its ACK was appended only
        // after the first 65 copies, beyond the first 64-event IPC page.
        void SetAcknowledgement(string state)
        {
            using var db = new LocalDatabase(Path.Combine(profile, "copy-history.db"), ct);
            using var change = db.Prepare("""
                UPDATE copy_replay_events SET state=? WHERE operation_id=? AND phase=3 AND sequence>64
                    AND sequence<=(SELECT through_sequence FROM copy_replay_cursor WHERE id=1)
                """);
            change.Bind(1, state).Bind(2, oldest.ToString("N")).Run();
            Assert.Equal(1, db.Changes);
        }

        await using var reopened = new PilotDesktopController(install, profile, false);
        SetAcknowledgement("inconsistent");
        try
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => reopened.RefreshAsync(true, ct));
        }
        finally { SetAcknowledgement("acknowledged"); }
        var recovered = await reopened.RefreshAsync(true, ct);
        Assert.Equal(LocalCopyHistoryPage.Size, recovered.Copies.Length);
        Assert.DoesNotContain(recovered.Copies, row => row.Id == oldest);
    }
}
