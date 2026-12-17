using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class OperationHistoryTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("history-").FullName;
    public void Dispose() => Directory.Delete(_folder, true);

    [Fact]
    public void SearchJoinsRotatedStartAndFinishAndIncludesFailureDetails()
    {
        var journal = new OperationJournal(Path.Combine(_folder, "log.jsonl"), 1);
        journal.Started("move", "one", [@"R:\photos\Cover.jpg"], @"D:\album");
        journal.Failed("move", "one", new IOException("Disk full"), new() { Duration = TimeSpan.FromSeconds(5), Bytes = 256 });
        var rows = OperationHistory.Load(journal, []);
        var hit = Assert.Single(OperationHistory.Filter(rows, "album COVER disk", "failed"));
        Assert.Equal(256UL, hit.Detail!.Bytes);
        Assert.False(hit.Retryable);
        Assert.Empty(OperationHistory.Filter(rows, "cover", "completed"));
    }

    [Fact]
    public void CurrentSessionRetainsRetryAndDuplicatePassIsNotListedTwice()
    {
        var journal = new OperationJournal(Path.Combine(_folder, "log.jsonl"));
        var row = new OperationRecord { Kind = "copy", Sources = [@"D:\abc"], Destination = @"R:\", Status = "cancelled" };
        journal.Started("copy", "one", row.Sources, row.Destination);
        journal.Cancelled("copy", "one");
        journal.Started("Sync Photos", "two", [@"D:\Trip"], @"R:\cloud");
        var rows = OperationHistory.Load(journal, [row]);
        Assert.Equal(2, rows.Count);
        Assert.True(Assert.Single(OperationHistory.Filter(rows, "", "session")).Retryable);
        Assert.Equal("Sync Photos", Assert.Single(OperationHistory.Filter(rows, "trip", "started")).Record.Kind);
    }

    [Fact]
    public async Task IndependentWindowsAppendToOneJournal()
    {
        var path = Path.Combine(_folder, "windows.jsonl");
        await Task.WhenAll(Enumerable.Range(0, 6).Select(window => Task.Run(() =>
        {
            var journal = new OperationJournal(path);
            for (var i = 0; i < 40; i++)
            {
                var id = $"{window}-{i}";
                journal.Started("copy", id, [id]);
                journal.Completed("copy", id);
            }
        })));
        var rows = OperationHistory.Load(new OperationJournal(path), []);
        Assert.Equal(240, rows.Count);
        Assert.All(rows, row =>
        {
            Assert.Equal("completed", row.Record.Status);
            Assert.Equal(row.Record.Id, Assert.Single(row.Record.Sources));
        });
    }
}
