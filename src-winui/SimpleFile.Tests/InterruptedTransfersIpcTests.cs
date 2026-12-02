using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// <c>recover_interrupted_transfers</c>: after a start, the app asks the file service to clean up what a
/// transfer that was cut short left, and reads what was done.
/// </summary>
public class InterruptedTransfersIpcTests
{
    [Fact]
    public async Task TheRequestHasNoParametersAndItsAnswerIsRead()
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
                finishedMoves = 3,
                removed = 2,
                restored = 1,
                kept = new[] { @"D:\dest\.a.txt.0123456789abcdef.sumafile-partial" },
                keptCount = 25,
                unreachable = new[] { @"E:\Backup" },
                unreachableCount = 2,
                failed = new[] { @"D:\dest\locked" },
                failedCount = 1,
                recycled = new[] { @"D:\dest\report.docx" },
                recycledCount = 4,
                resumable = new[]
                {
                    new
                    {
                        operation = "move",
                        destination = @"E:\Backup",
                        items = new[] { new { source = @"D:\Films", destination = @"E:\Backup\Films" } },
                    },
                },
            });
        var result = await call;

        Assert.Equal("recover_interrupted_transfers", request.Method);
        var parameters = Assert.IsType<JsonElement>(request.Params);
        Assert.Empty(parameters.EnumerateObject());
        Assert.Equal(3, result.FinishedMoves);
        Assert.Equal(2, result.Removed);
        Assert.Equal(1, result.Restored);
        Assert.Equal([@"D:\dest\.a.txt.0123456789abcdef.sumafile-partial"], result.Kept);
        Assert.Equal(25, result.KeptCount);
        Assert.Equal([@"E:\Backup"], result.Unreachable);
        Assert.Equal(2, result.UnreachableCount);
        Assert.Equal([@"D:\dest\locked"], result.Failed);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal([@"D:\dest\report.docx"], result.Recycled);
        Assert.Equal(4, result.RecycledCount);
        var resumable = Assert.Single(result.Resumable);
        Assert.Equal("move", resumable.Operation);
        Assert.Equal(@"E:\Backup", resumable.Destination);
        var item = Assert.Single(resumable.Items);
        Assert.Equal(@"D:\Films", item.Source);
        Assert.Equal(@"E:\Backup\Films", item.Destination);
        Assert.Equal("error", item.Action);
    }

    /// <summary>A service with nothing to do answers zeros and an empty list, never a missing one.</summary>
    [Fact]
    public async Task AnAnswerWithNothingDoneIsEmpty()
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
                finishedMoves = 0, removed = 0, restored = 0, kept = Array.Empty<string>(), keptCount = 0,
                unreachable = Array.Empty<string>(), unreachableCount = 0, failed = Array.Empty<string>(), failedCount = 0,
                recycled = Array.Empty<string>(), recycledCount = 0,
            });
        var result = await call;

        Assert.Equal(
            0,
            result.FinishedMoves + result.Removed + result.Restored + result.KeptCount + result.UnreachableCount
            + result.FailedCount + result.RecycledCount);
        Assert.Empty(result.Recycled);
        // A service of an earlier version sends no such field: nothing can be continued.
        Assert.Empty(result.Resumable);
        Assert.Empty(result.Kept);
        Assert.Empty(result.Unreachable);
        Assert.Empty(result.Failed);
    }

    /// <summary>The app's file service passes the request through.</summary>
    [Fact]
    public async Task TheFileServicePassesItThrough()
    {
        var ipc = new RecoveringIpc();
        var service = new FileOperationService(ipc);

        var result = await service.RecoverInterruptedTransfersAsync(CancellationToken.None);

        Assert.Equal(1, ipc.Asked);
        Assert.Equal(2, result.Removed);
    }

    private sealed class RecoveringIpc : NullIpc
    {
        public int Asked { get; private set; }

        public override Task<InterruptedTransfers> RecoverInterruptedTransfersAsync(CancellationToken ct = default)
        {
            Asked++;
            return Task.FromResult(new InterruptedTransfers { Removed = 2 });
        }
    }
}
