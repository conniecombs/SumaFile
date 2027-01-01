using System.Text.Json;
using System.Text.Json.Nodes;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>Use the service's JSON field names and the real pipe client, without serializing C# receipt models.</summary>
public sealed class TransferReceiptIpcTests
{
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

    // The Rust service tests serialize the same six sequences. Replace only
    // identifiers assigned when this client starts a pass.
    private static Task<TransferResult[]> ReplayAsync(string name, string[] sources, Action<JsonArray>? damage = null)
    {
        var path = Path.Combine(UiAuditSprint3Tests.FindRepoRoot(), "..", "ipc", "schema", "v1", "goldens",
            "transfer-receipts.sequences.json");
        var frames = JsonNode.Parse(File.ReadAllText(path))![name]!.AsArray();
        return CopyAsync(sources, async (server, id, operation) =>
        {
            // A late event from another pass must never add an item or invalidate this stream.
            await server.SendNotificationAsync(Protocol.TransferResultsEvent, new { operation_id = "old", results = new[] { Owned } });
            foreach (var node in frames)
            {
                var frame = node!.AsObject();
                if (frame.ContainsKey("id"))
                {
                    Assert.Equal(7, frame["id"]!.GetValue<int>());
                    frame["id"] = id;
                }

                if ((frame["params"] ?? frame["error"]?["data"]) is { } payload)
                {
                    Assert.Equal("transfer-op", payload["operation_id"]!.GetValue<string>());
                    payload["operation_id"] = operation;
                }
            }

            damage?.Invoke(frames);
            foreach (var frame in frames)
                await server.SendBinaryFrameAsync(JsonSerializer.SerializeToUtf8Bytes(frame));
        });
    }

    [Theory]
    [InlineData("inline", false)]
    [InlineData("streamed", false)]
    [InlineData("uncertain-inline", true)]
    [InlineData("uncertain-streamed", true)]
    public async Task OnlyOwnedReceiptsGrantUndoAcrossInlineAndStreamedReplies(string example, bool partial)
    {
        string[] sources = [@"D:\in\matched.jpg", @"D:\in\owned.jpg"];
        if (partial) sources = [.. sources, @"D:\in\other.jpg"];
        var call = ReplayAsync(example, sources);
        TransferResult[] receipts;
        if (partial)
        {
            // Cancellation cannot mask an uncertain publication or authorize replaying a move.
            var error = await Assert.ThrowsAsync<TransferOperationException>(() => call);
            var outcome = error.Outcome;
            Assert.Equal("cancelled", outcome.Status);
            var failed = Assert.Single(outcome.Failed);
            Assert.Equal("uncertain", failed.Kind);
            Assert.Equal(sources[2], failed.Source);
            Assert.Equal(@"E:\out\other.jpg", failed.Destination);
            Assert.Equal("UNCERTAIN_DESTINATION: Lost reply", failed.Error);
            Assert.True(TransferHoldReview.Required(error.Message, outcome));
            Assert.Empty(TransferRetryPlan.FailedFiles(outcome, [], @"E:\out", move: true, unconfirmed: true));
            receipts = outcome.Committed;
        }
        else receipts = await call;
        Assert.Equal(sources[..2], receipts.Select(item => item.Source));
        Assert.Equal([@"E:\out\matched.jpg", @"E:\out\owned.jpg"], receipts.Select(item => item.Destination));
        Assert.NotNull(receipts[0].Changes);
        Assert.False(receipts[0].CanUndo);
        Assert.Null(receipts[1].Changes);
        Assert.Equal("owned-version", receipts[1].Revision);
        Assert.True(receipts[1].CanUndo);
    }

    [Fact]
    public async Task ACancelledMergeOwnsOnlyTheConfirmedAdditionsAndKeepsItsPendingRoot()
    {
        const string root = @"D:\in\album from the spring trip";
        var cancelled = await Assert.ThrowsAsync<TransferCanceledException>(() => ReplayAsync("cancelled-merge", [root]));
        Assert.Equal(root, Assert.Single(cancelled.Pending));
        var album = Assert.Single(cancelled.Committed);
        Assert.Equal(root, album.Source);
        Assert.Equal(@"E:\out\album from the spring trip", album.Destination);
        Assert.True(album.CanUndo);
        var changes = Assert.IsType<TransferChanges>(album.Changes);
        Assert.Equal(6, changes.StreamedPaths);
        Assert.Equal(["added.jpg", @"new\bird.jpg"], changes.Files);
        Assert.Equal(["first", "second"], changes.Revisions);
        Assert.Equal("new", Assert.Single(changes.CreatedDirectories));
        Assert.Equal("folder", Assert.Single(changes.DirectoryRevisions));
        Assert.Empty(changes.RemovedSourceDirectories);
    }

    [Fact]
    public async Task RetainedCheckpointNamesTheExactKeepBothDestinationForRetry()
    {
        const string source = @"D:\in\clip.mov";
        var error = await Assert.ThrowsAsync<TransferOperationException>(() => ReplayAsync("retained-partial", [source]));
        var outcome = error.Outcome;
        Assert.Equal("failed", outcome.Status);
        Assert.Equal(source, Assert.Single(outcome.Pending));
        Assert.Equal(@"E:\out\clip.mov", Assert.Single(outcome.Failed).Destination);
        var kept = Assert.Single(outcome.KeptFiles);
        Assert.Equal(source, kept.Source);
        Assert.Equal(@"E:\out\clip (2).mov", kept.Destination);
        Assert.Equal(67108864UL, kept.Bytes);
        Assert.Equal("lease-42", kept.RecordId);
        Assert.Equal(42UL, kept.Generation);
        var retry = Assert.Single(TransferRetryPlan.FailedFiles(outcome, outcome.KeptFiles, @"E:\out", false, false));
        Assert.Equal(source, retry.Source);
        Assert.Equal(kept.Destination, retry.Destination);
    }

    [Theory]
    [InlineData("wrong operation")]
    [InlineData("repeated offset")]
    [InlineData("missing tail")]
    [InlineData("invalid path")]
    public async Task DamagedCheckpointEvidenceCannotAuthorizeRetry(string fault)
    {
        await Assert.ThrowsAsync<IOException>(() => ReplayAsync("retained-partial", [@"D:\in\clip.mov"], frames =>
        {
            var kept = frames.Single(frame => (string?)frame!["params"]?["field"] == "kept_files")!;
            switch (fault)
            {
                case "wrong operation": kept["params"]!["operation_id"] = "another-pass"; break;
                case "repeated offset": frames.Insert(frames.IndexOf(kept), kept.DeepClone()); break;
                case "missing tail": frames.Remove(kept); break;
                case "invalid path": kept["params"]!["kept_files"]![0]!["destination"] = " "; break;
                default: throw new ArgumentOutOfRangeException(nameof(fault));
            }
        }));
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
