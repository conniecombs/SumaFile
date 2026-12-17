using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class TransferPromptTests
{
    private static TransferConflictRequest Request(bool allowReplace = true) =>
        new(@"D:\out", ["a.txt"], false, [@"C:\in\a.txt"], AllowReplace: allowReplace);

    [Theory]
    [InlineData(TransferConflictActions.Replace)]
    [InlineData(TransferConflictActions.ReplaceOlder)]
    [InlineData(TransferConflictActions.ReplaceDifferent)]
    public async Task ApplyToAllHonorsEachTargetsReplaceRestrictionAndStaysWithinOneTransfer(string action)
    {
        var session = new TransferConflictSession();
        var prompts = new ScriptedTransferPrompts
        {
            Conflict = (request, _) => Task.FromResult<TransferConflictAnswer?>(request.AllowReplace
                ? new(action, ApplyToAll: true)
                : new(TransferConflictActions.KeepBoth)),
        };

        Assert.Equal(action, await session.ChooseAsync(prompts, Request(), default));
        Assert.Equal(TransferConflictActions.KeepBoth, await session.ChooseAsync(prompts, Request(false), default));
        Assert.Equal(action, await session.ChooseAsync(prompts, Request(), default));
        Assert.Equal(action, await new TransferConflictSession().ChooseAsync(prompts, Request(), default));

        Assert.Equal([true, false, true], prompts.Conflicts.Select(request => request.AllowReplace));
    }

    [Fact]
    public async Task AOneTimeChoiceAndDismissalLeaveTheNextQuestionOpen()
    {
        var session = new TransferConflictSession();
        var prompts = new ScriptedTransferPrompts
        {
            Conflict = (_, _) => Task.FromResult<TransferConflictAnswer?>(new(TransferConflictActions.Skip)),
        };

        Assert.Equal(TransferConflictActions.Skip, await session.ChooseAsync(prompts, Request(), default));
        prompts.Conflict = (_, _) => Task.FromResult<TransferConflictAnswer?>(null);
        Assert.Null(await session.ChooseAsync(prompts, Request(), default));
        Assert.False(session.TryGetSticky(out _));
        Assert.Equal(["conflict", "conflict"], prompts.Calls);
    }

    [Theory]
    [InlineData(TransferConflictActions.Replace, false)]
    [InlineData(TransferConflictActions.ReplaceOlder, false)]
    [InlineData(TransferConflictActions.ReplaceDifferent, false)]
    [InlineData("unknown", true)]
    public async Task DisallowedOrInvalidAnswersAreNeverRemembered(string action, bool allowReplace)
    {
        var session = new TransferConflictSession();
        var prompts = new ScriptedTransferPrompts
        {
            Conflict = (_, _) => Task.FromResult<TransferConflictAnswer?>(new(action, ApplyToAll: true)),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.ChooseAsync(prompts, Request(allowReplace), default));
        Assert.Single(prompts.Conflicts);
        Assert.False(session.TryGetSticky(out _));
    }

    [Fact]
    public async Task ALinkCannotReuseOrAcceptReplaceEvenWhenTheRequestOmittedTheRestriction()
    {
        var session = new TransferConflictSession();
        session.Remember(TransferConflictActions.Replace, applyToAll: true);
        var prompts = new ScriptedTransferPrompts
        {
            Conflict = (_, _) => Task.FromResult<TransferConflictAnswer?>(new(TransferConflictActions.Replace)),
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.ChooseAsync(prompts, Request() with { Links = true }, default));
        Assert.True(Assert.Single(prompts.Conflicts).Links);
    }

    [Fact]
    public async Task AlreadyCancelledTransfersNeitherAskNorReuseAStickyAnswer()
    {
        var session = new TransferConflictSession();
        var prompts = new ScriptedTransferPrompts();
        var cancelled = new CancellationToken(canceled: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ChooseAsync(prompts, Request(), cancelled));
        session.Remember(TransferConflictActions.Skip, applyToAll: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.ChooseAsync(prompts, Request(), cancelled));
        Assert.Empty(prompts.Conflicts);
    }

    [Fact]
    public async Task AReplacementAnswerArrivingAfterCancellationIsDiscarded()
    {
        using var source = new CancellationTokenSource();
        var session = new TransferConflictSession();
        var response = new TaskCompletionSource<TransferConflictAnswer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var prompts = new ScriptedTransferPrompts
        {
            Conflict = (_, token) =>
            {
                Assert.Equal(source.Token, token);
                return response.Task;
            },
        };

        var pending = session.ChooseAsync(prompts, Request(), source.Token);
        Assert.Single(prompts.Conflicts);
        source.Cancel();
        response.SetResult(new(TransferConflictActions.Replace, ApplyToAll: true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(session.TryGetSticky(out _));
    }
}
