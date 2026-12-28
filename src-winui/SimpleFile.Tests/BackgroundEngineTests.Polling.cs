using System.Diagnostics;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class BackgroundEngineTests
{
    [StagedFact]
    public async Task PollingChecksSelectedHistoryWithoutReopeningEveryFinishedCopy()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_BACKGROUND_TEST_ROOT")!;
        using var state = new TestProfile(root, "poll-profile");
        using var mode = WriterModeGate.EnterBackground();
        using var containment = JobObject.CreateKillOnCloseOnly();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var input = Directory.CreateDirectory(Path.Combine(root, "poll-input")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(root, "poll-output")).FullName;
        var profile = BackgroundTransfers.Profile;
        var targets = new Dictionary<Guid, string>();
        await using var sender = await BackgroundRuntime.OpenAsync(ct, containment);
        await using var view = new BackgroundMonitor(false, containment);

        async Task<Guid> PublishAsync(int number)
        {
            var name = $"item-{number}.txt";
            var source = Path.Combine(input, name);
            var target = Path.Combine(output, name);
            File.WriteAllText(source, name);
            var id = LocalCopyPilot.ReserveShared(profile, source, target);
            var receipt = await sender.Client.SubmitLocalCopyAsync(id.ToString("N"), source, target, ct);
            Assert.Equal("published", receipt.Reason);
            targets.Add(id, target);
            return id;
        }

        const int size = LocalCopyHistoryPage.Size;
        for (var i = 0; i < size; i++) await PublishAsync(i);
        var previous = await view.UpdateAsync(true, null, ct);
        Assert.Equal(size, previous.Copies.Length);
        var selected = previous.Copies[22];
        var other = previous.Copies[30];
        Assert.True(selected.UndoEligible);
        Assert.True(other.UndoEligible);
        File.WriteAllText(targets[selected.Id], "edited selected file");
        File.WriteAllText(targets[other.Id], "edited unselected file");

        for (var i = 0; i < 7; i++)
        {
            var arrival = await PublishAsync(size + i);
            var timer = Stopwatch.StartNew();
            var current = await view.UpdateAsync(false, null, ct, selected.Id);
            timer.Stop();
            Assert.Equal(size, current.Copies.Length);
            Assert.Equal(arrival, current.Copies[0].Id);
            Assert.True(current.Copies[0].UndoEligible);
            var reused = previous.Copies.Zip(current.Copies.Skip(1)).Count(pair => ReferenceEquals(pair.First, pair.Second));
            testOutput.WriteLine($"History poll {i + 1} took {timer.Elapsed.TotalMilliseconds:F2} ms and reused {reused} rows.");
            Assert.InRange(reused, size - 3, size - 2);
            Assert.False(current.Copies.Single(c => c.Id == selected.Id).UndoEligible);
            previous = current;
        }

        // A cached row is never authority to move a file changed externally.
        Assert.Same(other, previous.Copies.Single(c => c.Id == other.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            view.UpdateAsync(true, (controller, token) => controller.ChangeHistoryAsync(other, token), ct));
        Assert.Equal("edited unselected file", File.ReadAllText(targets[other.Id]));
        var manual = await view.UpdateAsync(true, null, ct);
        Assert.False(manual.Copies.Single(c => c.Id == other.Id).UndoEligible);
        Assert.True(await BackgroundRuntime.StopAsync(ct));
    }
}
