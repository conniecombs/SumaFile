using System.Text.Json;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// A large file that stops is kept to be continued. The file service names kept files in its answer at start,
/// and deletes matching receipts sent with <c>discard_kept_files</c>.
/// </summary>
public class KeptFilesIpcTests
{
    [Fact]
    public void CleanupPreservesTheFullGenerationAndReportsEveryOutcome()
    {
        const string json = """
            {"source":"src","destination":"dst","bytes":1024,"recordId":"receipt","generation":18446744073709551615}
            """;
        var checkpoint = JsonSerializer.Deserialize<TransferKept>(json)!;
        var request = JsonSerializer.SerializeToElement(new { checkpoints = new[] { checkpoint } });
        var sent = request.GetProperty("checkpoints")[0];
        Assert.Equal("receipt", sent.GetProperty("recordId").GetString());
        Assert.Equal(ulong.MaxValue, sent.GetProperty("generation").GetUInt64());

        var result = JsonSerializer.Deserialize<KeptFilesDiscarded>(
            """{"files":1,"bytes":1024,"stale":2,"busy":3,"failed":4}""")!;
        Assert.Equal((1, 1024UL, 2, 3, 4), (result.Files, result.Bytes, result.Stale, result.Busy, result.Failed));
    }

    [Fact]
    public async Task TheReceiptsAreSentAndTheCountsAreRead()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.DiscardKeptFilesAsync([
            new TransferKept { Destination = @"E:\Backup\film.mkv", RecordId = "A", Generation = 1 },
            new TransferKept { Destination = @"E:\Backup\show.mkv", RecordId = "B", Generation = ulong.MaxValue },
        ]);
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(request.Id, new { files = 2, bytes = 6_442_450_944L, stale = 1, busy = 2, failed = 3 });
        var result = await call;

        Assert.Equal("discard_kept_files", request.Method);
        var parameters = Assert.IsType<JsonElement>(request.Params);
        var checkpoints = parameters.GetProperty("checkpoints");
        Assert.Equal("A", checkpoints[0].GetProperty("recordId").GetString());
        Assert.Equal(ulong.MaxValue, checkpoints[1].GetProperty("generation").GetUInt64());
        Assert.Equal(1, result.Stale);
        Assert.Equal(2, result.Busy);
        Assert.Equal(3, result.Failed);
        Assert.Equal(2, result.Files);
        Assert.Equal(6_442_450_944UL, result.Bytes);
    }

    /// <summary>
    /// The answer at start names the kept files of a transfer, how much of them is on the drive, and whether
    /// the transfer had ended: then it is continued for those files alone.
    /// </summary>
    [Fact]
    public async Task TheAnswerAtStartNamesKeptFiles()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.RecoverInterruptedTransfersAsync();
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(
            request.Id,
            new
            {
                resumable = new object[]
                {
                    new
                    {
                        operation = "copy",
                        destination = @"E:\Backup",
                        items = Array.Empty<object>(),
                        keptFiles = new[] { new { source = @"D:\Films\film.mkv", destination = @"E:\Backup\film.mkv", bytes = 5_368_709_120L, recordId = "lease-id", generation = 77 } },
                        keptBytes = 5_368_709_120L,
                        ended = true,
                    },
                    // As a service of an earlier version answers: nothing kept, cut short.
                    new
                    {
                        operation = "move",
                        destination = @"E:\Other",
                        items = new[] { new { source = @"D:\a", destination = @"E:\Other\a" } },
                    },
                },
            });
        var result = await call;

        Assert.Equal(2, result.Resumable.Length);
        var kept = Assert.Single(result.Resumable[0].KeptFiles);
        Assert.Equal("lease-id", kept.RecordId);
        Assert.Equal(77UL, kept.Generation);
        Assert.Equal(@"D:\Films\film.mkv", kept.Source);
        Assert.Equal(@"E:\Backup\film.mkv", kept.Destination);
        Assert.Equal(5_368_709_120UL, kept.Bytes);
        Assert.Equal(5_368_709_120UL, result.Resumable[0].KeptBytes);
        Assert.True(result.Resumable[0].Ended);
        Assert.Empty(result.Resumable[0].Items);
        Assert.Empty(result.Resumable[1].KeptFiles);
        Assert.Equal(0UL, result.Resumable[1].KeptBytes);
        Assert.False(result.Resumable[1].Ended);
    }
}
