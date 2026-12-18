using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// <c>preflight_transfer</c>: before a transfer starts, the app asks the file service what is in its way.
/// </summary>
public class TransferPreflightIpcTests
{
    [Fact]
    public async Task LegacyReviewIpcStillSerializesDestinationAndGenerationVerbatim()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var service = new FileOperationService(client);
        var destination = @"D:\held";
        var call = service.ReviewTransferHoldAsync(destination, "", default);
        var query = await server.ReadRequestAsync();
        Assert.Equal("review_transfer_hold", query.Method);
        var args = Assert.IsType<JsonElement>(query.Params);
        Assert.Equal("", args.GetProperty("expected").GetString());
        Assert.Equal(destination, args.GetProperty("destination").GetString());
        await server.SendResultAsync(query.Id, "generation");
        var generation = await call;
        Assert.Equal("generation", generation);
        var second = service.ReviewTransferHoldAsync(destination, generation, default);
        var release = await server.ReadRequestAsync();
        Assert.Equal("review_transfer_hold", release.Method);
        args = Assert.IsType<JsonElement>(release.Params);
        Assert.Equal("generation", args.GetProperty("expected").GetString());
        Assert.Equal(destination, args.GetProperty("destination").GetString());
        await server.SendResultAsync(release.Id, "");
        Assert.Empty(await second);
    }

    [Fact]
    public async Task TheRequestNamesWhatGoesWhereAndItsAnswerIsRead()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.PreflightTransferAsync([@"D:\Films"], @"E:\", "copy");
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(
            request.Id,
            new
            {
                files = 12,
                bytes = 9_000_000_000UL,
                complete = true,
                neededBytes = 9_000_000_000UL,
                freeBytes = 1_000_000_000UL,
                fileSystem = "FAT32",
                maxFileBytes = 4_294_967_295UL,
                findings = new object[]
                {
                    new { kind = "no_space", count = 12, bytes = 9_000_000_000UL, examples = Array.Empty<string>(), detail = "" },
                    new { kind = "too_large", count = 1, bytes = 5_000_000_000UL, examples = new[] { @"D:\Films\a.mkv" }, detail = "" },
                },
            });
        var result = await call;

        Assert.Equal("preflight_transfer", request.Method);
        var parameters = Assert.IsType<JsonElement>(request.Params);
        Assert.Equal(@"D:\Films", parameters.GetProperty("sources")[0].GetString());
        Assert.Equal(@"E:\", parameters.GetProperty("destination").GetString());
        Assert.Equal("copy", parameters.GetProperty("operation").GetString());
        Assert.Equal(12UL, result.Files);
        Assert.Equal(9_000_000_000UL, result.NeededBytes);
        Assert.Equal(1_000_000_000UL, result.FreeBytes);
        Assert.Equal("FAT32", result.FileSystem);
        Assert.Equal(4_294_967_295UL, result.MaxFileBytes);
        Assert.Equal(["no_space", "too_large"], result.Findings.Select(finding => finding.Kind));
        Assert.Equal([@"D:\Films\a.mkv"], result.Findings[1].Examples);
    }

    /// <summary>A volume that does not say what it has free: the fields are null, not zero.</summary>
    [Fact]
    public async Task AVolumeThatDoesNotAnswerLeavesItsFiguresOut()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.PreflightTransferAsync([@"D:\a.txt"], @"\\nas\share", "move");
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(
            request.Id,
            new
            {
                files = 1, bytes = 10, complete = true, neededBytes = 10, freeBytes = (ulong?)null, fileSystem = "",
                maxFileBytes = (ulong?)null, findings = Array.Empty<object>(),
            });
        var result = await call;

        Assert.Null(result.FreeBytes);
        Assert.Null(result.MaxFileBytes);
        Assert.Empty(result.Findings);
    }

    /// <summary>The app's file service says "copy" or "move" for the caller.</summary>
    [Theory]
    [InlineData(false, "copy")]
    [InlineData(true, "move")]
    public async Task TheFileServiceNamesTheOperation(bool move, string operation)
    {
        var asked = new List<string>();
        var ipc = new ConfigurableIpc
        {
            PreflightTransferHandler = (sources, destination, asks, _) =>
            {
                asked.Add($"{string.Join("|", sources)} -> {destination} ({asks})");
                return Task.FromResult(new TransferPreflight { Files = 1 });
            },
        };
        var service = new FileOperationService(ipc);

        var result = await service.PreflightTransferAsync([@"D:\a"], @"E:\", move, CancellationToken.None);

        Assert.Equal([$@"D:\a -> E:\ ({operation})"], asked);
        Assert.Equal(1UL, result.Files);
    }
}
