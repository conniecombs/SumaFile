using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferHoldCheckTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sumafile-review-");
    private string From(string name) => Path.Combine(_root.FullName, "source", name);
    private string To(string name) => Path.Combine(_root.FullName, "destination", name);
    private TransferItemRequest Pair(string name) => new() { Source = From(name), Destination = To(name) };

    public TransferHoldCheckTests()
    {
        Directory.CreateDirectory(From("folder"));
        Directory.CreateDirectory(To("folder"));
    }

    public void Dispose() => _root.Delete(recursive: true);

    [Fact]
    public void MatchingRequiresContentAndTheCheckDoesNotModifyAnyPath()
    {
        File.WriteAllText(From("folder/same"), "hello");
        File.WriteAllText(To("folder/same"), "hello");
        File.WriteAllText(From("folder/changed"), "aaaa");
        File.WriteAllText(To("folder/changed"), "bbbb");
        File.SetLastWriteTimeUtc(To("folder/changed"), File.GetLastWriteTimeUtc(From("folder/changed")));
        File.WriteAllText(From("folder/missing"), "original");
        File.WriteAllText(To("folder/unrelated"), "other");
        File.WriteAllText(From("folder/.a.sumafile-partial"), "keep");
        File.WriteAllText(To("source-gone"), "only copy");

        var check = new TransferHoldCheck(default);
        check.Compare([Pair("folder"), Pair("source-gone")]);

        Assert.Equal(1, check.Matching);
        Assert.Equal(1, check.Different);
        Assert.Equal(1, check.Missing);
        Assert.Equal(2, check.Manual);
        Assert.Equal(0, check.Unreadable);
        Assert.Equal(4, check.Examples.Count);
        Assert.Equal("aaaa", File.ReadAllText(From("folder/changed")));
        Assert.Equal("bbbb", File.ReadAllText(To("folder/changed")));
        Assert.Equal("only copy", File.ReadAllText(To("source-gone")));
        Assert.Equal("other", File.ReadAllText(To("folder/unrelated")));
        Assert.Equal("keep", File.ReadAllText(From("folder/.a.sumafile-partial")));
        Assert.False(File.Exists(To("folder/missing")));
    }

    [Fact]
    public void BusyFilesAreUnreadableAndNeverReportedAsMissing()
    {
        File.WriteAllText(From("busy"), "same");
        File.WriteAllText(To("busy"), "same");
        using var busy = File.Open(To("busy"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var check = new TransferHoldCheck(default);
        check.Compare([Pair("busy")]);
        Assert.Equal(1, check.Unreadable);
        Assert.Equal(0, check.Missing);
        Assert.Equal(0, check.Matching);
    }

    [Fact]
    public void RepeatedReadFailuresStopTheCheckBeforeMorePairsAreOpened()
    {
        File.WriteAllText(From("busy"), "same");
        File.WriteAllText(To("busy"), "same");
        using var busy = File.Open(To("busy"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var check = new TransferHoldCheck(default);
        check.Compare(Enumerable.Repeat(Pair("busy"), 3).Append(Pair("later")));
        Assert.Equal(3, check.Unreadable);
        Assert.Equal(0, check.Manual);
        Assert.Contains("partial", check.Summary);
    }

    [Fact]
    public void CancellationPreventsLookingAtTheNextFile()
    {
        using var cancellation = new CancellationTokenSource();
        File.WriteAllText(From("present"), "a");
        File.WriteAllText(To("present"), "a");
        IEnumerable<TransferItemRequest> Inputs()
        {
            yield return Pair("present");
            cancellation.Cancel();
            yield return Pair("absent");
        }

        var check = new TransferHoldCheck(cancellation.Token);
        Assert.Throws<OperationCanceledException>(() => check.Compare(Inputs()));
        Assert.Equal(1, check.Matching);
        Assert.Equal(0, check.Manual);
        Assert.Equal(0, check.Unreadable);
    }

    [Fact]
    public void ReviewingAPagedSelectionDoesNotAdvanceItsSavedState()
    {
        var store = new TransferQueueStore(_root.FullName);
        using var ticket = store.Reserve(Enumerable.Range(1, 600).Select(i => From($"file-{i}")).ToArray(),
            To("folder"), move: false);
        ticket.Mark(SavedTransferState.Review);
        var check = new TransferHoldCheck(default);
        check.Compare(ticket.ReviewItems(default));
        Assert.Equal(600, check.Manual);
        Assert.Equal(12, check.Examples.Count);
        Assert.Equal(SavedTransferState.Review, ticket.Header.State);
    }

    [Fact]
    public void ALinkIsExcludedEvenWhenItPointsAtAnOrdinaryFile()
    {
        File.WriteAllText(From("link"), "example");
        File.WriteAllText(To("actual"), "example");
        try { File.CreateSymbolicLink(To("link"), To("actual")); }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException) { return; }
        var check = new TransferHoldCheck(default);
        check.Compare([Pair("link")]);
        Assert.Equal(1, check.Manual);
        Assert.Equal(0, check.Matching);
    }
}
