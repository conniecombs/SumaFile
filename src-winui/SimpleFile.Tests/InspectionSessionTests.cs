using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class InspectionSessionTests
{
    [Fact]
    public void NewInspectionSupersedesOnlyItsOwnKind()
    {
        using var operations = new UtilityOperationRegistry();
        using var preview = new InspectionSession(operations, "Quick Look", () => true);
        using var old = new InspectionSession(operations, "Properties", () => true);
        using var next = new InspectionSession(operations, "Properties", () => true);
        Assert.True(old.Token.IsCancellationRequested);
        old.Dispose();
        Assert.True(preview.IsCurrent);
        Assert.True(next.IsCurrent);
        operations.CancelAll();
        Assert.False(preview.IsCurrent);
        Assert.False(next.IsCurrent);
    }

    [Fact]
    public async Task ClosingWithAnOutstandingReadRejectsTheLatePreviewAndReleasesBothViewsOnce()
    {
        using var operations = new UtilityOperationRegistry();
        using var session = new InspectionSession(operations, "Quick Look", () => true);
        using var navigation = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        var release = new List<string>();
        Assert.True(session.AcceptPreview(session.Token, () => release.Add("initial")));
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> FinishAsync()
        {
            await read.Task;
            return session.AcceptPreview(navigation.Token, () => release.Add("late"));
        }

        var pending = FinishAsync();
        session.Cancel();
        Assert.True(navigation.IsCancellationRequested);
        session.Dispose();
        read.SetResult();
        Assert.False(await pending);
        session.Dispose();
        Assert.Equal(["initial", "late"], release);
    }

    [Fact]
    public void LateNavigationCannotReplaceTheVisiblePreview()
    {
        using var operations = new UtilityOperationRegistry();
        using var session = new InspectionSession(operations, "Quick Look", () => true);
        var released = new List<string>();
        Assert.True(session.AcceptPreview(session.Token, () => released.Add("first")));
        Assert.True(session.AcceptPreview(session.Token, () => released.Add("second")));
        Assert.False(session.AcceptPreview(new CancellationToken(true), () => released.Add("obsolete")));
        Assert.Equal(["first", "obsolete"], released);
        session.ClearPreview();
        session.ClearPreview();
        Assert.Equal(["first", "obsolete", "second"], released);
    }

    [Fact]
    public void SkippedPresentationReleasesThePreparedViewEvenWithoutAClosedEvent()
    {
        using var operations = new UtilityOperationRegistry();
        var released = 0;
        using (var session = new InspectionSession(operations, "Quick Look", () => true))
        {
            Assert.True(session.AcceptPreview(session.Token, () => ++released));
        }
        Assert.Equal(1, released);
    }

    [Fact]
    public void WorkspaceChangeRejectsAnOtherwiseSuccessfulRead()
    {
        using var operations = new UtilityOperationRegistry();
        var current = true;
        using var session = new InspectionSession(operations, "Quick Look", () => current);
        var released = 0;
        current = false;
        Assert.False(session.IsCurrent);
        Assert.False(session.AcceptPreview(session.Token, () => ++released));
        Assert.Equal(1, released);
    }
}
