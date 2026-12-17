using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferValidationTests
{
    [Fact]
    public async Task InterleavedTransfersDoNotConsumeEachOthersReplies()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(token);
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var pending = new List<(int Id, string Name, Task<TransferResult[]> Task)>();
        for (int i = 0; i < 32; i++)
        {
            string name = $"source-{i}";
            var response = i % 2 == 0
                ? client.CopyWithProgressAsync([name], "out", name, "error", token)
                : client.MoveWithProgressAsync([name], "out", name, "error", token);
            var request = await server.ReadRequestAsync(token);
            Assert.Equal(i % 2 == 0 ? Protocol.CopyWithProgressMethod : Protocol.MoveWithProgressMethod, request.Method);
            Assert.Equal(name, Assert.IsType<System.Text.Json.JsonElement>(request.Params).GetProperty("operationId").GetString());
            pending.Add((request.Id, name, response));
        }

        foreach (var (id, name, _) in pending.AsEnumerable().Reverse())
        {
            await server.SendResultAsync(id, new[] { new { source = name, destination = $"out/{name}" } }, token);
        }

        foreach (var (_, name, response) in pending)
        {
            var result = Assert.Single(await response);
            Assert.Equal(name, result.Source);
            Assert.Equal($"out/{name}", result.Destination);
        }
    }

    [Fact]
    public void LateDuplicateAndOutOfOrderUpdatesCannotInflateRetryTotals()
    {
        var state = new TransferProgressAccumulator();
        static ProgressUpdate Message(string id, ulong bytes) => new()
        {
            OperationId = id, OperationType = "copy", Current = bytes, Total = 100,
            Transferred = bytes, CurrentFiles = 1, TotalFiles = 2, Status = "running",
        };
        for (int i = 0; i < 100; i++)
        {
            var current = $"pass-{i}";
            state.BeginPass(current);
            state.Apply(Message(current, 40));
            state.Apply(Message(current, 40));
            state.Apply(Message(current, 20));
            state.Apply(Message($"pass-{i - 1}", 100));
            state.CompletePass([], _ => (0, 0));
        }
        state.BeginPass("last");
        var final = state.Apply(Message("last", 5));
        Assert.Equal(4005UL, final.Current);
        Assert.Equal(4005UL, final.Transferred);
        Assert.Equal(101UL, final.CurrentFiles);
    }
}
