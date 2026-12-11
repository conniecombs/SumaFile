using System.Text.Json;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// A large file that stops is kept to be continued. The file service names kept files in its answer at start,
/// and deletes them when the app names their destinations with <c>discard_kept_files</c>.
/// </summary>
public class KeptFilesIpcTests
{
    [Fact]
    public async Task TheDestinationsAreSentAndTheCountIsRead()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.DiscardKeptFilesAsync([@"E:\Backup\film.mkv", @"E:\Backup\show.mkv"]);
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(request.Id, new { files = 2, bytes = 6_442_450_944L });
        var result = await call;

        Assert.Equal("discard_kept_files", request.Method);
        var parameters = Assert.IsType<JsonElement>(request.Params);
        Assert.Equal(
            [@"E:\Backup\film.mkv", @"E:\Backup\show.mkv"],
            parameters.GetProperty("destinations").EnumerateArray().Select(path => path.GetString()));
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
                        keptFiles = new[] { new { source = @"D:\Films\film.mkv", destination = @"E:\Backup\film.mkv", bytes = 5_368_709_120L } },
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
