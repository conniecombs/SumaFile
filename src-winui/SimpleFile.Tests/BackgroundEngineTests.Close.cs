using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [StagedFact]
    public async Task ClosingTheMonitorDoesNotResumeOrCancelAPausedJobWithoutConsent()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "close-profile");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = deadline.Token;
        var input = Directory.CreateDirectory(Path.Combine(root, "close-source")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "close-target")).FullName;
        var source = Path.Combine(input, "close.bin");
        var target = Path.Combine(output, "close.bin");
        WriteSample(source, 384);
        var original = Fingerprint(source);
        var profile = BackgroundTransfers.Profile;
        var app = BackgroundTransfers.Install;
        await using var sender = await BackgroundRuntime.OpenAsync(ct, containment);
        await using var observer = await PilotRuntime.ConnectAsync(app, profile, ct);
        await using var monitor = new BackgroundMonitor(false, containment);
        await monitor.UpdateAsync(true, null, ct);
        Assert.False((await monitor.InspectCloseAsync(ct)).HasWork);
        var id = LocalCopyPilot.ReserveShared(profile, source, target);
        var key = id.ToString("N");
        var send = sender.Client.SubmitLocalCopyAsync(key, source, target, ct);
        // Trigger the pause after staging begins. This deliberately
        // exercises the checkpoint after verification, not initial admission.
        while (!Directory.EnumerateFiles(output, "*.sumafile-partial").Any())
        {
            Assert.False(send.IsCompleted);
            await Task.Delay(1, ct);
        }
        // Admission between desktop polls must not disappear or become a
        // control for an operation that has never been shown.
        var unseen = await monitor.InspectCloseAsync(ct);
        Assert.True(unseen.HasWork);
        Assert.Null(unseen.Transfer);
        await monitor.UpdateAsync(false, null, ct);
        var plan = await monitor.InspectCloseAsync(ct);
        Assert.True(plan.CanPause);
        var paused = await monitor.UpdateAsync(true, (owner, token) => owner.ControlOnCloseAsync(plan, true, token), ct);
        Assert.True(plan.ConfirmedPause(paused));
        var held = await observer.Client.GetLocalCopyPauseAsync(observer.Epoch, key, ct);
        Assert.True(held.Paused);
        var staged = Assert.Single(Directory.EnumerateFiles(output, "*.sumafile-partial"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            monitor.UpdateAsync(true, (owner, token) => owner.ControlOnCloseAsync(plan, false, token), ct));

        if (Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_DESKTOP_SMOKE") == "1")
        {
            using var window = await LaunchWindowAsync(app, input, output, WindowProbe.LeavePaused, containment, ct);
            await window.WaitForExitAsync(ct);
            Assert.Equal(0, window.ExitCode);
            var closed = PilotUiLifetime.Status(profile);
            Assert.False(closed.Running || closed.CanRestart);
            Assert.Equal(0, closed.LastExitCode);
            Assert.Equal(held, await observer.Client.GetLocalCopyPauseAsync(observer.Epoch, key, ct));
            Assert.False(send.IsCompleted || File.Exists(target));
            using var reopened = await LaunchWindowAsync(app, input, output, WindowProbe.CancelPaused, containment, ct);
            await send.WaitAsync(ct);
            while (!(await observer.Client.GetLocalCopySnapshotAsync(key, ct)).Acknowledged)
                await Task.Delay(25, ct);
            Assert.True(reopened.CloseMainWindow());
            await reopened.WaitForExitAsync(ct);
            Assert.Equal(0, reopened.ExitCode);
            Checked("desktop close choices");
        }
        else
        {
            var cancel = await monitor.InspectCloseAsync(ct);
            Assert.False(cancel.CanPause);
            await monitor.UpdateAsync(true, (owner, token) => owner.ControlOnCloseAsync(cancel, false, token), ct);
            await send.WaitAsync(ct);
            await monitor.UpdateAsync(true, null, ct);
        }
        var final = await LocalCopyPilot.ReadSnapshotAsync(observer.Client, profile, id, ct);
        Assert.Equal(observer.Epoch, final.Epoch);
        Assert.Equal("needsReview", final.State);
        Assert.Equal("ownershipUncertain", final.Receipt?.Reason);
        Assert.True(final.Acknowledged);
        Assert.Equal(1, final.ReceiptCount);
        Assert.False(File.Exists(target));
        Assert.Equal(original, Fingerprint(source));
        Assert.Equal(original, Fingerprint(staged));
        var review = Assert.Single((await monitor.UpdateAsync(true, null, ct)).Copies);
        Assert.True(review.RequiresReview);
        Assert.False(review.UndoEligible);
        await monitor.UpdateAsync(true, (owner, token) => owner.PreserveAsync(review, token), ct);
        Assert.Equal(original, Fingerprint(staged));
        Assert.False(File.Exists(target));
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }
}
