using SimpleFile.Core;
using Xunit;
using static SimpleFile.Core.TransferOperationStatus;

namespace SimpleFile.Tests;

public sealed class EngineTransferResultTests
{
    [Fact]
    public void CompletionNamesOneFileWithoutLeakingItsParent()
    {
        foreach (var (move, replace, verb) in new[] { (true, false, "Moved"), (false, false, "Copied"), (false, true, "Replaced") })
        {
            var result = EngineTransferResult.Summarize([Completed], @"C:\private\one.txt", move, replace);
            Assert.Equal(Completed, result.Status);
            Assert.True(result.AnyCompleted);
            Assert.StartsWith(verb + " one.txt.", result.Message);
            Assert.DoesNotContain("private", result.Message);
        }
    }

    [Fact]
    public void SummaryDistinguishesUnconfirmedResultsFromSkips()
    {
        var result = EngineTransferResult.Summarize([Completed, Failed, Cancelled, Skipped], "one", false, false);
        Assert.Equal(Failed, result.Status);
        Assert.True(result.AnyCompleted);
        Assert.Contains("1 copied, 1 skipped, 1 cancelled, 1 failed or unconfirmed", result.Message);
        Assert.Equal(Cancelled, EngineTransferResult.Summarize([Completed, Cancelled], "one", true, false).Status);
        Assert.Equal(Failed, EngineTransferResult.Summarize([Running], "one", true, false).Status);
        Assert.Equal(Completed, EngineTransferResult.Summarize([Completed, Skipped], "one", false, false).Status);
        var skipped = EngineTransferResult.Summarize([Skipped], "one", false, false);
        Assert.False(skipped.AnyCompleted);
        Assert.Equal(Skipped, skipped.Status);
        Assert.Throws<ArgumentException>(() => EngineTransferResult.Summarize([], "one", false, false));
        Assert.Throws<ArgumentException>(() => EngineTransferResult.Summarize([Completed, Completed], "one", false, true));
    }
}
