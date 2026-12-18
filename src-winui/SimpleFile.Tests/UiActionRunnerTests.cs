using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class UiActionRunnerTests
{
    [Fact]
    public async Task StartsOnTheCallingThreadAndWaitsForCompletion()
    {
        var events = new List<string>();
        var runner = new UiActionRunner((_, _) => events.Add("error"), events.Add);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handling = runner.RunAsync("Drop", async () =>
        {
            events.Add("handled");
            await ready.Task;
            events.Add("finished");
        });

        Assert.Equal(["handled"], events);
        Assert.False(handling.IsCompleted);
        ready.SetResult();
        await handling;
        Assert.Equal(["handled", "finished"], events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailuresBeforeOrAfterAwaitAreReportedOnceWithoutWritingPrivateText(bool asynchronous)
    {
        var log = new List<string>();
        var alerts = new List<(string Title, string Message)>();
        var runner = new UiActionRunner((title, message) => alerts.Add((title, message)), log.Add);
        var failure = new IOException(@"Cannot open C:\private\personal.txt");
        await runner.RunAsync("My private search", () => asynchronous ? Task.FromException(failure) : throw failure);

        Assert.Equal(("My private search", failure.Message), Assert.Single(alerts));
        var line = Assert.Single(log);
        Assert.Contains(nameof(FailuresBeforeOrAfterAwaitAreReportedOnceWithoutWritingPrivateText), line);
        Assert.Contains(nameof(IOException), line);
        Assert.Contains($"0x{failure.HResult:X8}", line);
        Assert.DoesNotContain("private", line);
        Assert.DoesNotContain("personal.txt", line);
    }

    [Fact]
    public async Task RequestedCancellationIsSilentAndAnUnsignalledCancellationIsOnlyLogged()
    {
        var events = new List<string>();
        var runner = new UiActionRunner((_, _) => events.Add("error"), events.Add);
        await runner.RunAsync("Search", () => Task.FromCanceled(new CancellationToken(true)));
        Assert.Empty(events);
        await runner.RunAsync("Search", () => throw new OperationCanceledException());
        Assert.Contains(nameof(OperationCanceledException), Assert.Single(events));
    }

    [Fact]
    public async Task LateFailureAfterCloseIsLoggedWithoutAccessingTheWindow()
    {
        var events = new List<string>();
        var runner = new UiActionRunner((_, _) => events.Add("error"), events.Add);
        var work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handling = runner.RunAsync("Open", () => work.Task, _ => events.Add("inline"));
        runner.Close();
        work.SetException(new IOException());
        await handling;
        Assert.Contains(nameof(IOException), Assert.Single(events));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnInterruptedDialogActionCleansUpBeforeReportingAndIgnoresClosedControls(bool close)
    {
        var events = new List<string>();
        var runner = new UiActionRunner((_, message) => events.Add(message), _ => { });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = runner.RunAsync("Refresh", async () =>
        {
            try { await gate.Task; }
            finally { events.Add("idle"); }
        });
        if (close) runner.Close();
        gate.SetException(new IOException("Unavailable"));
        await work;
        Assert.Equal(close ? new[] { "idle" } : ["idle", "Unavailable"], events);
    }

    [Fact]
    public async Task DisplayAndLogFailuresCannotEscapeOrTriggerRecursiveNotifications()
    {
        var displayed = 0;
        var runner = new UiActionRunner((_, _) =>
        {
            ++displayed;
            throw new InvalidOperationException();
        }, _ => throw new IOException());
        await runner.RunAsync("Open", () => throw new IOException());
        Assert.Equal(1, displayed);
        string? inline = null;
        await runner.RunAsync("Browse", () => throw new IOException("Unavailable"), message => inline = message);
        Assert.Equal("Unavailable", inline);
        Assert.Equal(1, displayed);
    }
}
