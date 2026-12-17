using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// F23 of the audit of 2026-12-09. An Undo is at work on its files when another action finishes and is recorded.
/// That clears what can be redone: nothing that was undone before it may come back after it. The Undo that was at
/// work then put its entry onto Redo all the same, and Redo ran an action from before the new one.
/// </summary>
public class UndoStackOrderTests
{
    private static UndoEntry Entry(string name, List<string> log, TaskCompletionSource? gate = null, bool fails = false) => new()
    {
        Description = name,
        Undo = async _ =>
        {
            if (gate is not null) await gate.Task;
            if (fails) throw new InvalidOperationException($"{name} cannot be undone");
            log.Add($"undo {name}");
        },
        Redo = async _ =>
        {
            if (gate is not null) await gate.Task;
            if (fails) throw new InvalidOperationException($"{name} cannot be redone");
            log.Add($"redo {name}");
        },
    };

    [Fact]
    public async Task AnActionRecordedWhileAnUndoIsAtWorkLeavesNothingToRedo()
    {
        var log = new List<string>();
        var stack = new UndoStack();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stack.Push(Entry("rename", log, gate));

        var undoing = stack.UndoAsync();
        stack.Push(Entry("copy", log));
        gate.SetResult();
        await undoing;

        Assert.False(stack.CanRedo, "the rename was undone before the copy: it is not redone after it");
        Assert.Equal(["copy"], stack.History);
        await stack.RedoAsync();
        Assert.Equal(["undo rename"], log);
    }

    [Fact]
    public async Task AnUndoThatFailsWhileAnActionIsRecordedGoesBackBelowThatAction()
    {
        var log = new List<string>();
        var stack = new UndoStack();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        stack.Push(Entry("first", log));
        stack.Push(Entry("rename", log, gate, fails: true));

        var undoing = stack.UndoAsync();
        stack.Push(Entry("copy", log));
        gate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => undoing);

        // Still to undo, in the order the actions were done.
        Assert.Equal(["first", "rename", "copy"], stack.History);
    }

    [Fact]
    public async Task ARedoThatFailsAfterAnActionWasRecordedIsNotOfferedAgain()
    {
        var log = new List<string>();
        var stack = new UndoStack();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rename = Entry("rename", log);
        stack.Push(rename);
        await stack.UndoAsync();
        Assert.True(stack.CanRedo);

        // The redo waits on a gate and then fails; an action is recorded meanwhile.
        var stuck = new UndoStack();
        var failing = Entry("move", log, gate, fails: true);
        stuck.Push(failing);
        gate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => stuck.UndoAsync());
        Assert.Equal(["move"], stuck.History);

        var redoGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = new UndoStack();
        var entry = new UndoEntry
        {
            Description = "paste",
            Undo = _ => Task.CompletedTask,
            Redo = async _ =>
            {
                await redoGate.Task;
                throw new InvalidOperationException("paste cannot be redone");
            },
        };
        other.Push(entry);
        await other.UndoAsync();
        var redoing = other.RedoAsync();
        other.Push(Entry("copy", log));
        redoGate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => redoing);

        Assert.False(other.CanRedo, "recording the copy cleared what could be redone");
        Assert.Equal(["copy"], other.History);
    }

    [Fact]
    public async Task WithNothingRecordedMeanwhileUndoAndRedoAreAsTheyWere()
    {
        var log = new List<string>();
        var stack = new UndoStack();
        stack.Push(Entry("rename", log));
        stack.Push(Entry("copy", log));

        await stack.UndoAsync();
        Assert.Equal("copy", stack.NextRedoDescription);
        await stack.UndoAsync();
        await stack.RedoAsync();
        await stack.RedoAsync();

        Assert.Equal(["undo copy", "undo rename", "redo rename", "redo copy"], log);
        Assert.Equal(["rename", "copy"], stack.History);
        Assert.False(stack.CanRedo);
    }

    [Fact]
    public async Task ManyThreadsRecordingAndUndoingLeaveTheStackWhole()
    {
        var stack = new UndoStack();
        var log = new List<string>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            for (var index = 0; index < 200; index++)
            {
                stack.Push(new UndoEntry { Description = $"{worker}-{index}", Undo = _ => Task.CompletedTask, Redo = _ => Task.CompletedTask });
                if (index % 3 == 0) await stack.UndoAsync();
                if (index % 7 == 0) await stack.RedoAsync();
                _ = stack.CanUndo && stack.CanRedo;
                _ = stack.History.Count;
            }
        })));

        Assert.All(stack.Entries, entry => Assert.NotNull(entry));
        Assert.Empty(log);
    }
}
