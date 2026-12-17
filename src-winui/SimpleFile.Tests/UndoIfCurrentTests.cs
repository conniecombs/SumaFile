using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class UndoIfCurrentTests
{
    // Adjacent operations can have identical labels, even when they touched different files.
    private static UndoEntry Copy(Func<CancellationToken, Task> undo) => new()
    {
        Description = "Copy 1 item",
        Undo = undo,
        Redo = _ => Task.CompletedTask,
    };

    [Fact]
    public async Task MatchingLabelsCannotAuthorizeAnotherEntry()
    {
        var stack = new UndoStack();
        var first = Copy(_ => throw new InvalidOperationException("Unexpected first undo"));
        var second = Copy(_ => throw new InvalidOperationException("Unexpected second undo"));
        stack.Push(first);
        var reviewed = stack.NextUndo!;
        stack.Push(second);

        Assert.False(await stack.UndoIfCurrentAsync(reviewed));

        Assert.Equal([first, second], stack.Entries);
        Assert.False(stack.CanRedo);
    }

    [Fact]
    public async Task ASecondRequestCannotConsumeAnOlderEntryOrClearTheNoticeAndRedo()
    {
        var stack = new UndoStack();
        var earlier = Copy(_ => throw new InvalidOperationException("Unexpected older undo"));
        var calls = 0;
        UndoEntry reviewed = null!;
        reviewed = Copy(_ =>
        {
            calls++;
            reviewed.Notice = "Some files were already gone.";
            return Task.CompletedTask;
        });
        stack.Push(earlier);
        stack.Push(reviewed);

        Assert.True(await stack.UndoIfCurrentAsync(reviewed));
        Assert.False(await stack.UndoIfCurrentAsync(reviewed));
        Assert.Equal(1, calls);
        Assert.Same(earlier, stack.NextUndo);
        Assert.Equal("Some files were already gone.", stack.LastNotice);
        await stack.RedoAsync();
        Assert.Same(reviewed, stack.NextUndo);
    }

    [Fact]
    public async Task DroppingTheOnlyEntryWhileTheDialogIsOpenLeavesNothingToUndo()
    {
        var stack = new UndoStack();
        var reviewed = Copy(_ => throw new InvalidOperationException("Unexpected dropped undo"));
        stack.Push(reviewed);
        stack.DropNextUndo();

        Assert.False(await stack.UndoIfCurrentAsync(reviewed));
        Assert.False(stack.CanUndo);
        Assert.False(stack.CanRedo);
    }

    [Fact]
    public async Task ANewActionWhileWaitingForAnotherReplayInvalidatesTheRequest()
    {
        var stack = new UndoStack();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewed = Copy(_ => throw new InvalidOperationException("Unexpected reviewed undo"));
        var newer = Copy(_ => throw new InvalidOperationException("Unexpected newer undo"));
        stack.Push(reviewed);
        stack.Push(Copy(_ => release.Task));

        var running = stack.UndoAsync();
        Assert.Same(reviewed, stack.NextUndo);
        var queued = stack.UndoIfCurrentAsync(reviewed);
        Assert.False(queued.IsCompleted);
        stack.Push(newer);
        release.SetResult();
        await running;

        Assert.False(await queued);
        Assert.Equal([reviewed, newer], stack.Entries);
        Assert.False(stack.CanRedo);
    }

    [Fact]
    public async Task AFailedUndoReturnsBelowAnyNewerActionAndReleasesReplay()
    {
        var stack = new UndoStack();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewed = Copy(_ => release.Task);
        var newer = Copy(_ => Task.CompletedTask);
        stack.Push(reviewed);

        var running = stack.UndoIfCurrentAsync(reviewed);
        stack.Push(newer);
        release.SetException(new IOException("Access denied"));
        await Assert.ThrowsAsync<IOException>(() => running);

        Assert.Equal([reviewed, newer], stack.Entries);
        Assert.False(stack.CanRedo);
        Assert.True(await stack.UndoIfCurrentAsync(newer));
        Assert.Same(reviewed, stack.NextUndo);
    }

    [Fact]
    public void RemovingAFailedActionCannotDiscardANewerActionWithTheSameLabel()
    {
        var stack = new UndoStack();
        var failed = Copy(_ => Task.CompletedTask);
        var newer = Copy(_ => Task.CompletedTask);
        stack.Push(failed);
        stack.Push(newer);

        Assert.False(stack.DropIfCurrent(failed));
        Assert.Equal([failed, newer], stack.Entries);
        Assert.True(stack.DropIfCurrent(newer));
        Assert.Same(failed, stack.NextUndo);
        Assert.True(stack.DropIfCurrent(failed));
        Assert.False(stack.DropIfCurrent(failed));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DroppingANewerEntryDuringAFailedUndoPreservesRelativeOrder(bool dropOlder)
    {
        var stack = new UndoStack();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var older = Copy(_ => Task.CompletedTask);
        var reviewed = Copy(_ => release.Task);
        var newer = Copy(_ => Task.CompletedTask);
        var last = Copy(_ => Task.CompletedTask);
        stack.Push(older);
        stack.Push(reviewed);
        var running = stack.UndoIfCurrentAsync(reviewed);
        stack.Push(newer);
        Assert.True(stack.DropIfCurrent(newer));
        if (dropOlder) Assert.True(stack.DropIfCurrent(older));
        stack.Push(last);
        release.SetException(new IOException("Access denied"));
        await Assert.ThrowsAsync<IOException>(() => running);

        Assert.Equal(dropOlder ? new[] { reviewed, last } : [older, reviewed, last], stack.Entries);
    }

    [Fact]
    public async Task CancellingAQueuedRequestLeavesItsEntryAvailable()
    {
        var stack = new UndoStack();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewed = Copy(_ => Task.CompletedTask);
        stack.Push(reviewed);
        stack.Push(Copy(_ => release.Task));
        var running = stack.UndoAsync();
        using var cancellation = new CancellationTokenSource();
        var queued = stack.UndoIfCurrentAsync(reviewed, cancellation.Token);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
        release.SetResult();
        await running;

        Assert.Same(reviewed, stack.NextUndo);
        Assert.True(await stack.UndoIfCurrentAsync(reviewed));
    }
}
