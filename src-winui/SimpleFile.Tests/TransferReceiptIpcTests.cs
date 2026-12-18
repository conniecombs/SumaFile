using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>Use the service's JSON field names and the real pipe client, without serializing C# receipt models.</summary>
public sealed class TransferReceiptIpcTests
{
    private static readonly object Matched = new
    {
        source = @"D:\in\matched.jpg", destination = @"E:\out\matched.jpg",
        changes = new { files = Array.Empty<string>(), created_dirs = Array.Empty<string>(), removed_source_dirs = Array.Empty<string>() },
    };
    private static readonly object Owned = new
    {
        source = @"D:\in\owned.jpg", destination = @"E:\out\owned.jpg", revision = "owned-version",
    };
    private static readonly object Uncertain = new
    {
        source = @"D:\in\other.jpg", destination = @"E:\out\other.jpg", kind = "uncertain", error = "Lost reply",
    };

    private static async Task<TransferResult[]> CopyAsync(string[] sources, Func<FakeIpcServer, int, string, Task> reply)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(token);
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var transfer = new FileOperationService(client).CopyAsync(sources, @"E:\out", "error", ct: token);
        var request = await server.ReadRequestAsync(token);
        Assert.Equal(Protocol.CopyWithProgressMethod, request.Method);
        var operation = Assert.IsType<JsonElement>(request.Params).GetProperty("operationId").GetString();
        Assert.False(string.IsNullOrEmpty(operation));
        await reply(server, request.Id, operation!);

        // FileOperationService clears the pass's settings even when its receipt is rejected.
        var read = await server.ReadRequestAsync(token);
        Assert.Equal(Protocol.GetDbSettingMethod, read.Method);
        await server.SendResultAsync(read.Id, "{}", token);
        var write = await server.ReadRequestAsync(token);
        Assert.Equal(Protocol.SetDbSettingMethod, write.Method);
        await server.SendResultAsync(write.Id, null, token);
        return await transfer.WaitAsync(token);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OnlyOwnedReceiptsGrantUndoAcrossInlineAndStreamedReplies(bool partial, bool streamed)
    {
        string[] sources = [@"D:\in\matched.jpg", @"D:\in\owned.jpg"];
        if (partial) sources = [.. sources, @"D:\in\other.jpg"];
        var call = CopyAsync(sources, async (server, id, operation) =>
        {
            // A late event from another pass must not create a third receipt or invalidate the stream.
            await server.SendNotificationAsync(Protocol.TransferResultsEvent, new { operation_id = "old", results = new[] { Owned } });
            var committed = new[] { Matched, Owned };
            if (!partial)
            {
                if (streamed)
                    foreach (var item in committed)
                        await server.SendNotificationAsync(Protocol.TransferResultsEvent, new { operation_id = operation, results = new[] { item } });
                await server.SendResultAsync(id, streamed ? Array.Empty<object>() : committed);
                return;
            }

            if (streamed)
            {
                await server.SendNotificationAsync(Protocol.TransferResultsEvent,
                    new { operation_id = operation, field = "committed", offset = 0, results = committed });
                await server.SendNotificationAsync(Protocol.TransferResultsEvent,
                    new { operation_id = operation, field = "failed", offset = 0, failed = new[] { Uncertain } });
            }
            // A cancellation racing an uncertain result must still surface the uncertainty.
            await server.SendErrorAsync(id, Protocol.ErrApplication, "Interrupted", new
            {
                operation_id = operation, status = "cancelled", skipped = Array.Empty<object>(), pending = Array.Empty<string>(),
                committed = streamed ? Array.Empty<object>() : committed,
                failed = streamed ? Array.Empty<object>() : new[] { Uncertain },
                stream_counts = streamed ? new { committed = 2, skipped = 0, failed = 1, pending = 0, kept_files = 0 } : null,
            });
        });

        TransferResult[] receipts;
        if (partial)
        {
            var outcome = (await Assert.ThrowsAsync<TransferOperationException>(() => call)).Outcome;
            Assert.Equal("uncertain", Assert.Single(outcome.Failed).Kind);
            receipts = outcome.Committed;
        }
        else receipts = await call;
        Assert.Equal(sources[..2], receipts.Select(item => item.Source));
        Assert.NotNull(receipts[0].Changes);
        Assert.False(receipts[0].CanUndo);
        Assert.Null(receipts[1].Changes);
        Assert.Equal("owned-version", receipts[1].Revision);
        Assert.True(receipts[1].CanUndo);
    }

    [Theory]
    [InlineData(null, @"E:\out\owned.jpg", false)]
    [InlineData(" ", @"E:\out\owned.jpg", true)]
    [InlineData(@"D:\in\owned.jpg", null, true)]
    [InlineData(@"D:\in\owned.jpg", "\t", false)]
    public async Task ACommitWithoutBothPathsCannotGrantWholeItemUndo(string? source, string? destination, bool streamed)
    {
        await Assert.ThrowsAsync<IOException>(() => CopyAsync([@"D:\in\owned.jpg"], async (server, id, operation) =>
        {
            // The wire serializer omits null properties. Keep the legitimate revision to isolate the bad path.
            var rows = new[] { new { source, destination, revision = "owned-version" } };
            if (streamed)
                await server.SendNotificationAsync(Protocol.TransferResultsEvent, new { operation_id = operation, results = rows });
            await server.SendResultAsync(id, streamed ? Array.Empty<object>() : rows);
        }));
    }

    [Theory]
    [InlineData("skipped", false)]
    [InlineData("skipped", true)]
    [InlineData("kept_files", false)]
    [InlineData("kept_files", true)]
    public async Task MissingSourceInAPartialReceiptCannotReachRetrySelection(string field, bool streamed)
    {
        await Assert.ThrowsAsync<IOException>(() => CopyAsync([@"D:\in\owned.jpg"], async (server, id, operation) =>
        {
            var rows = new[] { new { destination = @"E:\out\owned.jpg" } };
            var data = new Dictionary<string, object> { ["operation_id"] = operation, ["status"] = "failed" };
            if (streamed)
            {
                await server.SendNotificationAsync(Protocol.TransferResultsEvent, new Dictionary<string, object>
                {
                    ["operation_id"] = operation, ["field"] = field, ["offset"] = 0, [field] = rows,
                });
                var counts = new Dictionary<string, int>
                {
                    ["committed"] = 0, ["skipped"] = 0, ["failed"] = 0, ["pending"] = 0, ["kept_files"] = 0,
                };
                counts[field] = 1;
                data["stream_counts"] = counts;
            }
            else data[field] = rows;
            await server.SendErrorAsync(id, Protocol.ErrApplication, "Interrupted", data);
        }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task AChangeChunkNeedsACorrespondingStreamedReceipt(int index)
    {
        await Assert.ThrowsAsync<IOException>(() => CopyAsync([@"D:\in\owned.jpg"], async (server, id, operation) =>
        {
            await server.SendNotificationAsync(Protocol.TransferChangesEvent, new
            {
                operation_id = operation, result_index = index, field = "files", offset = 0, paths = new[] { "child.jpg" },
            });
            await server.SendResultAsync(id, new[] { Owned });
        }));
    }

    [Theory]
    [InlineData("wrong operation")]
    [InlineData("missing result")]
    [InlineData("incomplete revisions")]
    [InlineData("repeated offset")]
    [InlineData("out of order")]
    [InlineData("missing tail")]
    public async Task AnIncompleteOrMisdirectedReplyCannotSupplyUndoOrRetryEntries(string fault)
    {
        await Assert.ThrowsAsync<IOException>(() => CopyAsync([@"D:\in\owned.jpg", @"D:\in\other.jpg"], async (server, id, operation) =>
        {
            if (fault == "wrong operation")
            {
                await server.SendErrorAsync(id, Protocol.ErrApplication, "Interrupted", new
                {
                    operation_id = "old", status = "failed", committed = new[] { Owned }, failed = new[] { Uncertain },
                    skipped = Array.Empty<object>(), pending = Array.Empty<string>(),
                });
                return;
            }
            if (fault == "missing result")
            {
                await server.SendBinaryFrameAsync(JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id }));
                return;
            }
            if (fault == "incomplete revisions")
            {
                await server.SendResultAsync(id, new[] { new
                {
                    source = @"D:\in\owned.jpg", destination = @"E:\out\owned.jpg",
                    changes = new { files = new[] { "one", "two" }, revisions = new[] { "one-version" } },
                } });
                return;
            }

            // Equal counts alone cannot detect duplicated or reordered entries.
            var offsets = fault switch
            {
                "repeated offset" => new[] { 0, 0 },
                "out of order" => new[] { 1, 0 },
                _ => new[] { 0 },
            };
            foreach (var offset in offsets)
                await server.SendNotificationAsync(Protocol.TransferResultsEvent,
                    new { operation_id = operation, field = "committed", offset, results = new[] { Owned } });
            await server.SendErrorAsync(id, Protocol.ErrApplication, "Interrupted", new
            {
                operation_id = operation, status = "failed",
                stream_counts = new { committed = 2, skipped = 0, failed = 0, pending = 0, kept_files = 0 },
            });
        }));
    }
}
