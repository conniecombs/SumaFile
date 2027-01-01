using System.Text.Json;
using SimpleFile.Ipc;
using Xunit;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

public class NamedPipeJsonClientTests
{
    [Fact]
    public void LargeTransferPartsPreserveOneRequestAndExactOffsets()
    {
        var payload = new byte[8 * 1024 * 1024 + 31];
        new Random(42).NextBytes(payload);
        var offset = 0;
        var parts = 0;
        foreach (var frame in FrameCodec.EncodeTransferRequest(payload))
        {
            Assert.Equal((uint)frame.Length - 4, FrameCodec.DecodeLength(frame));
            Assert.True(frame.AsSpan(4, 4).SequenceEqual("SFT1"u8));
            Assert.Equal(payload.Length, BitConverter.ToInt32(frame, 8));
            Assert.Equal(offset, BitConverter.ToInt32(frame, 12));
            Assert.True(payload.AsSpan(offset, frame.Length - 16).SequenceEqual(frame.AsSpan(16)));
            offset += frame.Length - 16;
            parts++;
        }
        Assert.Equal(2, parts);
        Assert.Equal(payload.Length, offset);
    }

    [Fact]
    public async Task HandshakeAndHealth_RoundTrip()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var handshakeTask = client.HandshakeAsync("secret-token");
        var request = await server.ReadRequestAsync();
        Assert.Equal(Protocol.HandshakeMethod, request.Method);
        Assert.Equal(1, request.Id);
        var parameters = Assert.IsType<JsonElement>(request.Params);
        Assert.Equal("secret-token", parameters.GetProperty("authToken").GetString());
        Assert.True(parameters.GetProperty("binaryHotFrames").GetBoolean());

        await server.SendResultAsync(
            request.Id,
            new HandshakeResult
            {
                ProtocolVersion = 1,
                AppVersion = "1.0.1",
                Identifier = Protocol.Identifier,
                MethodCount = Protocol.DomainMethodCount,
            });

        var handshake = await handshakeTask;
        Assert.Equal(Protocol.Identifier, handshake.Identifier);
        Assert.Equal(Protocol.DomainMethodCount, handshake.MethodCount);

        var healthTask = client.HealthAsync();
        var healthRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.HealthMethod, healthRequest.Method);
        await server.SendResultAsync(healthRequest.Id, new HealthResult
        {
            Ok = true,
            ProtocolVersion = 1,
            AppVersion = "1.0.1",
        });

        var health = await healthTask;
        Assert.True(health.Ok);
        Assert.Equal("1.0.1", health.AppVersion);
    }

    [Fact]
    public void LocalCopyPilotHasItsOwnMethodSet()
    {
        Assert.Equal(Protocol.DomainMethodCount, Protocol.DomainMethods.Count);
        Assert.Equal(Protocol.PilotDomainMethodCount, Protocol.PilotDomainMethods.Count);
        Assert.Contains(Protocol.SubmitLocalCopyMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.SubmitLocalMoveMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.SubmitLocalReplaceMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.GetLocalCopyReceiptMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.GetLocalCopySnapshotMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.GetLocalCopyPageMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.WaitLocalCopyChangeMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.GetLocalCopyProgressMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.GetLocalCopyPauseMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.SetLocalCopyPauseMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.GetLocalCopyHistoryMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.ApplyLocalCopyHistoryMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.CancelLocalCopyMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.GetLocalCopyConflictMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.ResolveLocalCopyConflictMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.GetLocalCopyAdmissionMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.SetLocalCopyAdmissionMethod, Protocol.PilotDomainMethods);
        Assert.Contains(Protocol.AcknowledgeLocalCopyMethod, Protocol.PilotDomainMethods);
        Assert.All(Protocol.PilotDomainMethods, method => Assert.DoesNotContain(method, Protocol.DomainMethods));
    }

    private static JsonDocument ReadCopyGolden(string name)
    {
        var path = Path.Combine(UiAuditSprint3Tests.FindRepoRoot(), "..", "ipc", "schema", "v1", "goldens", name);
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    [Theory]
    [InlineData("local-replace.json")]
    [InlineData("local-folder.json")]
    public async Task ReviewedTransferSendsExactSelectionAndReceivesThePublishedReceipt(string fixture)
    {
        using var golden = ReadCopyGolden(fixture);
        var submit = golden.RootElement.GetProperty("submit");
        var expected = submit.GetProperty("params");
        string Field(string key) => expected.GetProperty(key).GetString()!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(ct);
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var pending = fixture == "local-folder.json"
            ? client.SubmitLocalFolderAsync(Field("epoch"), Field("operationId"), Field("source"),
                Field("destination"), Field("sourceRevision"), ct)
            : client.SubmitLocalReplaceAsync(Field("epoch"), Field("operationId"), Field("source"),
                Field("destination"), Field("sourceRevision"), Field("existingRevision"), ct);
        var request = await server.ReadRequestAsync(ct);
        Assert.Equal(submit.GetProperty("method").GetString(), request.Method);
        Assert.True(JsonElement.DeepEquals(expected, Assert.IsType<JsonElement>(request.Params)));
        var result = golden.RootElement.GetProperty("completed").GetProperty("result");
        await server.SendResultAsync(request.Id, result, ct);
        Assert.Equal(result.Deserialize<LocalCopyReceipt>(), await pending);
    }

    [Theory]
    [InlineData("idle", 3L)]
    [InlineData("changed", 5L)]
    public async Task LocalCopyPagesContinueThroughTheCapturedHighWaterThenWait(string hint, long highWater)
    {
        using var fixture = ReadCopyGolden("local-copy-page.json");
        using var receipts = ReadCopyGolden("local-copy-receipt.json");
        var receipt = receipts.RootElement.GetProperty("completed").GetProperty("result").Deserialize<LocalCopyReceipt>()!;
        var start = fixture.RootElement.GetProperty("request");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(token);
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        async Task<LocalCopyPage> ReadAsync(string key, LocalCopyPage? previous = null)
        {
            var pending = client.GetLocalCopyPageAsync(previous?.Epoch ?? "", previous?.NextSequence ?? 0,
                previous?.HighWater ?? 0, 2, token);
            var request = await server.ReadRequestAsync(token);
            Assert.Equal(start.GetProperty("method").GetString(), request.Method);
            var expected = previous is null ? start.GetProperty("params") : JsonSerializer.SerializeToElement(new
            {
                epoch = previous.Epoch, afterSequence = previous.NextSequence, throughSequence = previous.HighWater, limit = 2,
            });
            Assert.True(JsonElement.DeepEquals(expected, Assert.IsType<JsonElement>(request.Params)));
            var response = fixture.RootElement.GetProperty(key);
            Assert.Equal(response.GetProperty("id").GetInt32(), request.Id);
            await server.SendResultAsync(request.Id, response.GetProperty("result"), token);
            var page = await pending;
            Assert.Equal(fixture.RootElement.GetProperty("first").GetProperty("result").GetProperty("epoch").GetString(),
                page.Epoch);
            Assert.Equal(3L, page.HighWater);
            Assert.All(page.Entries, entry => Assert.Equal(receipt.OperationId, entry.OperationId));
            return page;
        }

        var first = await ReadAsync("first");
        Assert.Empty(Assert.IsType<string[]>(first.ActiveOperations));
        Assert.True(first.HasMore);
        Assert.Equal(2L, first.NextSequence);
        Assert.Equal(new[] { (1L, "accepted"), (2L, "completed") }, first.Entries.Select(e => (e.Sequence, e.State)));
        Assert.Null(first.Entries[0].Receipt);
        Assert.Equal(receipt, first.Entries[1].Receipt);
        var last = await ReadAsync("last", first);
        Assert.Null(last.ActiveOperations);
        Assert.False(last.HasMore);
        Assert.Equal(3L, last.NextSequence);
        var ack = Assert.Single(last.Entries);
        Assert.Equal((3L, "acknowledged"), (ack.Sequence, ack.State));
        Assert.Null(ack.Receipt);
        var empty = await ReadAsync("empty", last);
        Assert.False(empty.HasMore);
        Assert.Equal(last.NextSequence, empty.NextSequence);
        Assert.Empty(empty.Entries);

        var waitCall = client.WaitLocalCopyChangeAsync(empty.Epoch, empty.NextSequence, token);
        var wait = await server.ReadRequestAsync(token);
        var expectedWait = fixture.RootElement.GetProperty("wait");
        Assert.Equal(expectedWait.GetProperty("id").GetInt32(), wait.Id);
        Assert.Equal(expectedWait.GetProperty("method").GetString(), wait.Method);
        Assert.True(JsonElement.DeepEquals(expectedWait.GetProperty("params"), Assert.IsType<JsonElement>(wait.Params)));
        await server.SendResultAsync(wait.Id, fixture.RootElement.GetProperty(hint).GetProperty("result"), token);
        Assert.Equal(highWater, await waitCall);
    }

    [Fact]
    public async Task LocalCopyProgressAndCancellationKeepTheJobAndCommandIdentity()
    {
        using var fixture = ReadCopyGolden("local-copy-progress.json");
        var poll = fixture.RootElement.GetProperty("request");
        var cancel = fixture.RootElement.GetProperty("cancel");
        var epoch = poll.GetProperty("params").GetProperty("epoch").GetString()!;
        var operation = poll.GetProperty("params").GetProperty("operationId").GetString()!;
        var command = cancel.GetProperty("params").GetProperty("commandId").GetString()!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(token);
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        async Task<T> ReplyAsync<T>(Task<T> pending, JsonElement expected, string key)
        {
            var request = await server.ReadRequestAsync(token);
            var reply = fixture.RootElement.GetProperty(key);
            Assert.Equal(reply.GetProperty("id").GetInt32(), request.Id);
            Assert.Equal(expected.GetProperty("method").GetString(), request.Method);
            Assert.True(JsonElement.DeepEquals(expected.GetProperty("params"), Assert.IsType<JsonElement>(request.Params)));
            await server.SendResultAsync(request.Id, reply.GetProperty("result"), token);
            return await pending;
        }

        var active = await ReplyAsync(client.GetLocalCopyProgressAsync(epoch, operation, token), poll, "active");
        Assert.Equal(epoch, active.Epoch);
        Assert.Equal(operation, active.OperationId);
        Assert.True(active.Active);
        Assert.Equal(9L, active.Sample);
        Assert.Equal(4_294_967_297L, active.BytesTransferred);
        Assert.Equal(8_589_934_592L, active.TotalBytes);

        foreach (var reply in new[] { "accepted", "replayed" })
            Assert.True(await ReplyAsync(client.CancelLocalCopyAsync(epoch, operation, command, 1, token), cancel, reply));

        var inactive = await ReplyAsync(client.GetLocalCopyProgressAsync(epoch, operation, token), poll, "inactive");
        Assert.Equal(active with { Active = false, Sample = 0, BytesTransferred = 0, TotalBytes = 0 }, inactive);
    }

    [Fact]
    public async Task LocalCopyPauseDistinguishesARequestFromAWorkerAtRest()
    {
        using var fixture = ReadCopyGolden("local-copy-pause.json");
        var examples = fixture.RootElement;
        var poll = examples.GetProperty("get").GetProperty("params");
        var epoch = poll.GetProperty("epoch").GetString()!;
        var operation = poll.GetProperty("operationId").GetString()!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(ct);
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        async Task<LocalCopyPause> ExchangeAsync(string command, string result)
        {
            var example = examples.GetProperty(command);
            var args = example.GetProperty("params");
            var call = command == "get" ? client.GetLocalCopyPauseAsync(epoch, operation, ct) :
                client.SetLocalCopyPauseAsync(epoch, operation, args.GetProperty("commandId").GetString()!,
                    args.GetProperty("expectedVersion").GetInt64(), args.GetProperty("paused").GetBoolean(), ct);
            var request = await server.ReadRequestAsync(ct);
            Assert.Equal(example.GetProperty("method").GetString(), request.Method);
            Assert.True(JsonElement.DeepEquals(args, Assert.IsType<JsonElement>(request.Params)));
            var reply = examples.GetProperty(result);
            Assert.Equal(reply.GetProperty("id").GetInt32(), request.Id);
            await server.SendResultAsync(request.Id, reply.GetProperty("result"), ct);
            return await call;
        }

        var requested = await ExchangeAsync("pause", "requested");
        Assert.True(requested.Active && requested.Requested && !requested.Paused);
        Assert.Equal(requested with { Paused = true }, await ExchangeAsync("get", "parked"));
        var resumed = await ExchangeAsync("resume", "resumed");
        Assert.Equal(requested with { Requested = false, Version = 2 }, resumed);
        Assert.Equal(resumed with { Active = false }, await ExchangeAsync("get", "inactive"));
    }

    [Theory]
    [InlineData("redo", "restored")]
    [InlineData("review", "needsReview")]
    public async Task LocalCopyHistoryBindsActionsToTheReceiptAndVersion(string finalRequest, string outcomeState)
    {
        using var fixture = ReadCopyGolden("local-copy-history.json");
        var examples = fixture.RootElement;
        var query = examples.GetProperty("get").GetProperty("params");
        var epoch = query.GetProperty("epoch").GetString()!;
        var operation = query.GetProperty("operationId").GetString()!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(ct);
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        async Task ExchangeAsync(string command, string outcome)
        {
            var example = examples.GetProperty(command);
            var args = example.GetProperty("params");
            var call = command is "get" or "review" ? client.GetLocalCopyHistoryAsync(epoch, operation, ct) :
                client.ApplyLocalCopyHistoryAsync(epoch, operation, args.GetProperty("commandId").GetString()!,
                    args.GetProperty("expectedVersion").GetInt64(), command, args.GetProperty("receiptId").GetString()!,
                    args.GetProperty("intentDigest").GetString()!, ct);
            var request = await server.ReadRequestAsync(ct);
            Assert.Equal(example.GetProperty("id").GetInt32(), request.Id);
            Assert.Equal(example.GetProperty("method").GetString(), request.Method);
            Assert.True(JsonElement.DeepEquals(args, Assert.IsType<JsonElement>(request.Params)));
            var reply = examples.GetProperty(outcome);
            Assert.Equal(reply.GetProperty("id").GetInt32(), request.Id);
            var result = reply.GetProperty("result");
            await server.SendResultAsync(request.Id, result, ct);
            var history = await call;
            Assert.Equal(epoch, history.Epoch);
            Assert.Equal(operation, history.OperationId);
            Assert.Equal(outcome, history.State);
            Assert.Equal(result.GetProperty("version").GetInt64(), history.Version);
            Assert.Equal(result.GetProperty("commandId").GetString(), history.CommandId);
            Assert.Equal(result.GetProperty("revision").GetString(), history.Revision);
        }

        await ExchangeAsync("get", "copied");
        await ExchangeAsync("undo", "undone");
        // Alternatively a second client interrupted Redo and only a query is safe.
        await ExchangeAsync(finalRequest, outcomeState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalCopySkipUsesBothReviewedRevisionsAndSurfacesStaleDecisions(bool stale)
    {
        using var fixture = ReadCopyGolden("local-copy-conflict.json");
        var request = fixture.RootElement.GetProperty("request");
        var resolve = fixture.RootElement.GetProperty("resolve");
        var epoch = request.GetProperty("params").GetProperty("epoch").GetString()!;
        var operation = request.GetProperty("params").GetProperty("operationId").GetString()!;
        var command = resolve.GetProperty("params").GetProperty("commandId").GetString()!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(token);
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        async Task<int> ReadAsync(JsonElement expected)
        {
            var message = await server.ReadRequestAsync(token);
            Assert.Equal(expected.GetProperty("id").GetInt32(), message.Id);
            Assert.Equal(expected.GetProperty("method").GetString(), message.Method);
            Assert.True(JsonElement.DeepEquals(expected.GetProperty("params"), Assert.IsType<JsonElement>(message.Params)));
            return message.Id;
        }

        var pending = client.GetLocalCopyConflictAsync(epoch, operation, token);
        var conflict = fixture.RootElement.GetProperty("conflict").GetProperty("result");
        await server.SendResultAsync(await ReadAsync(request), conflict, token);
        var reviewed = await pending;
        Assert.Equal("source-revision", reviewed.SourceRevision);
        Assert.Equal("destination-revision", reviewed.DestinationRevision);
        Assert.Equal(operation + "-destination", reviewed.ConflictId);

        var skip = client.ResolveLocalCopyConflictAsync(reviewed.Epoch, reviewed.OperationId, command,
            reviewed.ConflictId, reviewed.Version, "skip", token);
        var id = await ReadAsync(resolve);
        if (stale)
        {
            await server.SendErrorAsync(id, Protocol.ErrApplication, "Stale decision", cancellationToken: token);
            var error = await Assert.ThrowsAsync<IpcException>(() => skip);
            Assert.Equal(Protocol.ErrApplication, error.Code);
            return;
        }
        using var receipts = ReadCopyGolden("local-copy-receipt.json");
        await server.SendResultAsync(id, receipts.RootElement.GetProperty("failed").GetProperty("result"), token);
        var receipt = await skip;
        Assert.Equal(operation, receipt.OperationId);
        Assert.Equal(reviewed.SourceRevision, receipt.SourceRevision);
        Assert.Equal("failed", receipt.Status);
        Assert.Equal("destinationExists", receipt.Reason);
        Assert.False(receipt.UndoEligible);
        Assert.Null(receipt.Revision);
    }

    [Fact]
    public async Task LocalCopyAdmissionRetryUsesTheSameCommandAndReturnsCurrentDrainState()
    {
        using var fixture = ReadCopyGolden("local-copy-admission.json");
        var get = fixture.RootElement.GetProperty("get");
        var set = fixture.RootElement.GetProperty("set");
        var command = set.GetProperty("params").GetProperty("commandId").GetString()!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(token);
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var pending = client.GetLocalCopyAdmissionAsync(token);
        var request = await server.ReadRequestAsync(token);
        Assert.Equal(get.GetProperty("method").GetString(), request.Method);
        Assert.Null(request.Params);
        await server.SendResultAsync(request.Id, fixture.RootElement.GetProperty("open").GetProperty("result"), token);
        var open = await pending;
        Assert.Equal(0L, open.Version);
        Assert.False(open.Frozen);
        Assert.False(open.Drained);
        Assert.Null(open.CapacityBlock);

        async Task<LocalCopyAdmission> FreezeAsync(string key)
        {
            var call = client.SetLocalCopyAdmissionAsync(open.Epoch, command, open.Version, true, token);
            var freeze = await server.ReadRequestAsync(token);
            Assert.Equal(set.GetProperty("method").GetString(), freeze.Method);
            Assert.True(JsonElement.DeepEquals(set.GetProperty("params"), Assert.IsType<JsonElement>(freeze.Params)));
            var response = fixture.RootElement.GetProperty(key);
            Assert.Equal(response.GetProperty("id").GetInt32(), freeze.Id);
            await server.SendResultAsync(freeze.Id, response.GetProperty("result"), token);
            return await call;
        }

        var freezing = await FreezeAsync("freezing");
        Assert.Equal(open with { Version = 1, Frozen = true }, freezing);
        Assert.Equal(freezing with { Drained = true }, await FreezeAsync("drained"));
    }

    [Theory]
    [InlineData("catalogFull")]
    [InlineData("pendingFull")]
    public async Task LocalCopyAdmissionReportsCapacityIndependentlyOfFreeze(string reason)
    {
        using var fixture = ReadCopyGolden("local-copy-admission.json");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(token);
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var pending = client.GetLocalCopyAdmissionAsync(token);
        var request = await server.ReadRequestAsync(token);
        Assert.Equal(Protocol.GetLocalCopyAdmissionMethod, request.Method);
        await server.SendResultAsync(request.Id, fixture.RootElement.GetProperty(reason).GetProperty("result"), token);
        var state = await pending;
        Assert.Equal(reason, state.CapacityBlock);
        Assert.Equal(0L, state.Version);
        Assert.False(state.Frozen);
        Assert.False(state.Drained);
    }

    [Theory]
    [InlineData("proposed", 0)]
    [InlineData("accepted", 1)]
    [InlineData("terminal", 2)]
    [InlineData("projected", 3)]
    public async Task LocalCopySnapshotPreservesTheJobStateAndTerminalReceipt(string phase, long highWater)
    {
        using var fixture = ReadCopyGolden("local-copy-snapshot.json");
        var expected = fixture.RootElement.GetProperty("request");
        var operation = expected.GetProperty("params").GetProperty("operationId").GetString()!;
        var result = fixture.RootElement.GetProperty(phase).GetProperty("result");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(token);
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var pending = client.GetLocalCopySnapshotAsync(operation, token);
        var request = await server.ReadRequestAsync(token);
        Assert.Equal(expected.GetProperty("method").GetString(), request.Method);
        Assert.True(JsonElement.DeepEquals(expected.GetProperty("params"), Assert.IsType<JsonElement>(request.Params)));
        await server.SendResultAsync(request.Id, result, token);
        var snapshot = await pending;
        Assert.Equal(operation, snapshot.OperationId);
        Assert.Equal(result.GetProperty("epoch").GetString(), snapshot.Epoch);
        Assert.Equal(highWater, snapshot.HighWater);
        Assert.Equal(highWater < 2 ? phase : "completed", snapshot.State);
        Assert.Equal(highWater < 2 ? 0 : 1, snapshot.ReceiptCount);
        Assert.Equal(highWater == 3, snapshot.Acknowledged);
        if (highWater < 2)
        {
            Assert.Null(snapshot.Receipt);
        }
        else
        {
            using var receipts = ReadCopyGolden("local-copy-receipt.json");
            var completed = receipts.RootElement.GetProperty("completed").GetProperty("result");
            Assert.Equal(completed.Deserialize<LocalCopyReceipt>(), snapshot.Receipt);
        }
    }

    [Theory]
    [InlineData("completed", "completed", "published", "owned-revision")]
    [InlineData("needsReview", "needsReview", "ownershipUncertain", null)]
    [InlineData("failed", "failed", "destinationExists", null)]
    [InlineData("cancelledBeforeStart", "failed", "cancelledBeforeStart", null)]
    public async Task LocalCopyReceiptUsesTheSameQueueIdThroughAcknowledgement(
        string example, string outcome, string reason, string? revision)
    {
        using var fixture = ReadCopyGolden("local-copy-receipt.json");
        var submit = fixture.RootElement.GetProperty("submit");
        var lookup = fixture.RootElement.GetProperty("lookup");
        var acknowledge = fixture.RootElement.GetProperty("acknowledge");
        var acknowledged = fixture.RootElement.GetProperty("acknowledged").GetProperty("result");
        var result = fixture.RootElement.GetProperty(example).GetProperty("result");
        var operation = result.GetProperty("operationId").GetString()!;
        var source = result.GetProperty("source").GetString()!;
        var target = result.GetProperty("destination").GetString()!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var (server, client) = await FakeIpcServer.ConnectAsync(token);
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        async Task<T> ReplyAsync<T>(Task<T> pending, JsonElement expected, JsonElement reply)
        {
            var request = await server.ReadRequestAsync(token);
            Assert.Equal(expected.GetProperty("id").GetInt64(), request.Id);
            Assert.Equal(expected.GetProperty("method").GetString(), request.Method);
            Assert.True(JsonElement.DeepEquals(expected.GetProperty("params"), Assert.IsType<JsonElement>(request.Params)));
            await server.SendResultAsync(request.Id, reply, token);
            return await pending;
        }

        var receipt = await ReplyAsync(client.SubmitLocalCopyAsync(operation, source, target, token), submit, result);
        Assert.Equal(operation, receipt.OperationId);
        Assert.Equal(result.GetProperty("attemptId").GetString(), receipt.AttemptId);
        Assert.Equal(result.GetProperty("receiptId").GetString(), receipt.ReceiptId);
        Assert.Equal(result.GetProperty("intentDigest").GetString(), receipt.IntentDigest);
        Assert.Equal(2L, receipt.Sequence);
        Assert.Equal(source, receipt.Source);
        Assert.Equal("source-revision", receipt.SourceRevision);
        Assert.Equal(target, receipt.Destination);
        Assert.Equal(outcome, receipt.Status);
        Assert.Equal(reason, receipt.Reason);
        Assert.Equal(revision, receipt.Revision);
        Assert.Equal(revision is not null, receipt.UndoEligible);
        Assert.Equal(receipt, await ReplyAsync(client.GetLocalCopyReceiptAsync(operation, token), lookup, result));
        Assert.True(await ReplyAsync(client.AcknowledgeLocalCopyAsync(receipt.OperationId, receipt.ReceiptId,
            receipt.IntentDigest, receipt.Sequence, token), acknowledge, acknowledged));
    }

    [Fact]
    public async Task Invoke_MatchesResponsesByIdOutOfOrder()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var first = client.InvokeAsync<int>("alpha", new { });
        var firstRequest = await server.ReadRequestAsync();
        var second = client.InvokeAsync<int>("beta", new { });
        var secondRequest = await server.ReadRequestAsync();

        Assert.Equal("alpha", firstRequest.Method);
        Assert.Equal("beta", secondRequest.Method);
        Assert.Equal(2, client.InFlightCount);

        await server.SendResultAsync(secondRequest.Id, 20);
        await server.SendResultAsync(firstRequest.Id, 10);

        Assert.Equal(10, await first);
        Assert.Equal(20, await second);
        Assert.Equal(0, client.InFlightCount);
    }

    [Fact]
    public async Task ListDirectory_FiltersChunksByRequestId()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var seen = new List<DirectoryListingChunk>();
        var listingTask = client.ListDirectoryAsync(@"C:\Users\Public", seen.Add);
        var request = await server.ReadRequestAsync();
        Assert.Equal(Protocol.ListDirectoryMethod, request.Method);
        var parameters = Assert.IsType<JsonElement>(request.Params);
        Assert.Equal(@"C:\Users\Public", parameters.GetProperty("path").GetString());

        await server.SendNotificationAsync(
            Protocol.ListDirectoryChunkEvent,
            new DirectoryListingChunkNotification
            {
                RequestId = request.Id + 99,
                Path = @"C:\other",
                Entries = [],
                ChunkIndex = 0,
                Done = true,
            });
        await server.SendNotificationAsync(
            Protocol.ListDirectoryChunkEvent,
            new DirectoryListingChunkNotification
            {
                RequestId = request.Id,
                Path = @"C:\Users\Public",
                Parent = @"C:\Users",
                Entries =
                [
                    new FileEntry { Name = "notes.txt", Path = @"C:\Users\Public\notes.txt", Extension = "txt" },
                ],
                ChunkIndex = 0,
                Done = true,
            });
        await server.SendResultAsync(
            request.Id,
            new DirectoryListing
            {
                Path = @"C:\Users\Public",
                Parent = @"C:\Users",
                Entries =
                [
                    new FileEntry { Name = "notes.txt", Path = @"C:\Users\Public\notes.txt", Extension = "txt" },
                ],
            });

        var listing = await listingTask;
        Assert.Equal(@"C:\Users\Public", listing.Path);
        Assert.Single(listing.Entries);
        Assert.Single(seen);
        Assert.True(seen[0].Done);
        Assert.Equal("notes.txt", seen[0].Entries[0].Name);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListDirectory_LightStreamedRequestMergesMetadataOnlyResult(bool observeChunks)
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var seen = new List<DirectoryListingChunk>();
        var listingTask = client.ListDirectoryAsync(
            @"C:\Users\Public",
            observeChunks ? seen.Add : null,
            options: new ListDirectoryOptions
            {
                Mode = "light",
                FinalEntries = false,
                SortBy = "name",
                SortAscending = true,
                IncludeHidden = true,
            });
        var request = await server.ReadRequestAsync();
        var parameters = Assert.IsType<JsonElement>(request.Params);
        Assert.Equal("light", parameters.GetProperty("mode").GetString());
        Assert.False(parameters.GetProperty("finalEntries").GetBoolean());
        Assert.Equal("name", parameters.GetProperty("sortBy").GetString());
        Assert.True(parameters.GetProperty("sortAscending").GetBoolean());
        Assert.True(parameters.GetProperty("includeHidden").GetBoolean());

        await server.SendNotificationAsync(
            Protocol.ListDirectoryChunkEvent,
            new DirectoryListingChunkNotification
            {
                RequestId = request.Id,
                Path = @"C:\Users\Public",
                Parent = @"C:\Users",
                Entries =
                [
                    new FileEntry { Name = "notes.txt", Size = 42 },
                    new FileEntry { Name = "Documents", IsDir = true },
                ],
                ChunkIndex = 0,
                Done = true,
            });
        await server.SendResultAsync(
            request.Id,
            new DirectoryListing
            {
                Path = @"C:\Users\Public",
                Parent = @"C:\Users",
                Entries = [],
            });

        var listing = await listingTask;
        Assert.Equal(2, listing.Entries.Count);
        var entry = Assert.Single(listing.Entries, item => item.Name == "notes.txt");
        Assert.Equal(@"C:\Users\Public\notes.txt", entry.Path);
        Assert.Equal("txt", entry.Extension);
        var folder = Assert.Single(listing.Entries, item => item.Name == "Documents");
        Assert.True(folder.IsDir);
        Assert.Equal(@"C:\Users\Public\Documents", folder.Path);
        Assert.Equal("", folder.Extension);
        if (observeChunks)
        {
            Assert.Single(seen);
            Assert.Equal(@"C:\Users\Public\notes.txt", seen[0].Entries[0].Path);
            Assert.Equal(@"C:\Users\Public\Documents", seen[0].Entries[1].Path);
        }
        else Assert.Empty(seen);
    }

    [Fact]
    public async Task BinaryListDirectory_LightStreamedRequestNormalizesIconCriticalFields()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var seen = new List<DirectoryListingChunk>();
        var listingTask = client.ListDirectoryAsync(
            @"C:\Users\Public",
            seen.Add,
            options: new ListDirectoryOptions
            {
                Mode = "light",
                FinalEntries = false,
                SortBy = "name",
                SortAscending = true,
                IncludeHidden = true,
            });
        var request = await server.ReadRequestAsync();

        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeDirectoryListingChunk(
            new DirectoryListingChunkNotification
            {
                RequestId = request.Id,
                Path = @"C:\Users\Public",
                Parent = @"C:\Users",
                Entries =
                [
                    new FileEntry { Name = "notes.txt", Size = 42 },
                    new FileEntry { Name = "Documents", IsDir = true },
                ],
                ChunkIndex = 0,
                Done = true,
                IsNetwork = false,
            }));
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeDirectoryListingResult(
            request.Id,
            new DirectoryListing
            {
                Path = @"C:\Users\Public",
                Parent = @"C:\Users",
                Entries = [],
                IsNetwork = false,
            }));

        var listing = await listingTask;
        Assert.Equal(2, listing.Entries.Count);
        var file = Assert.Single(listing.Entries, item => item.Name == "notes.txt");
        Assert.Equal(@"C:\Users\Public\notes.txt", file.Path);
        Assert.Equal("txt", file.Extension);
        var folder = Assert.Single(listing.Entries, item => item.Name == "Documents");
        Assert.True(folder.IsDir);
        Assert.Equal(@"C:\Users\Public\Documents", folder.Path);
        Assert.Equal("", folder.Extension);
        Assert.Single(seen);
        Assert.Equal(@"C:\Users\Public\notes.txt", seen[0].Entries[0].Path);
        Assert.Equal(@"C:\Users\Public\Documents", seen[0].Entries[1].Path);
    }

    [Fact]
    public async Task BinaryListDirectory_DeliversChunksAndResult()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var seen = new List<DirectoryListingChunk>();
        var listingTask = client.ListDirectoryAsync(@"C:\Users\Public", seen.Add);
        var request = await server.ReadRequestAsync();

        var entry = new FileEntry
        {
            Name = "notes.txt",
            Path = @"C:\Users\Public\notes.txt",
            Extension = "txt",
            Size = 42,
            Modified = "2026-08-25 12:00",
        };

        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeDirectoryListingChunk(
            new DirectoryListingChunkNotification
            {
                RequestId = request.Id,
                Path = @"C:\Users\Public",
                Parent = @"C:\Users",
                Entries = [entry],
                ChunkIndex = 0,
                Done = true,
                IsNetwork = false,
            }));
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeDirectoryListingResult(
            request.Id,
            new DirectoryListing
            {
                Path = @"C:\Users\Public",
                Parent = @"C:\Users",
                Entries = [entry],
                IsNetwork = false,
            }));

        var listing = await listingTask;
        Assert.Single(seen);
        Assert.True(seen[0].Done);
        Assert.Equal(@"C:\Users\Public", listing.Path);
        Assert.Equal("notes.txt", listing.Entries[0].Name);
    }

    [Fact]
    public async Task On_DeliversNotificationsAndUnsubscribeStopsThem()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var seen = new List<string>();
        using (client.On<FileChangeEvent>(Protocol.FileChangeEvent, change => seen.Add(change.Path)))
        {
            var invoke = client.HealthAsync();
            var request = await server.ReadRequestAsync();
            await server.SendNotificationAsync(
                Protocol.FileChangeEvent,
                new FileChangeEvent { Path = @"C:\a.txt", Kind = "create" });
            await server.SendResultAsync(request.Id, new HealthResult { Ok = true, ProtocolVersion = 1 });
            await invoke;
        }

        var after = client.HealthAsync();
        var afterRequest = await server.ReadRequestAsync();
        await server.SendNotificationAsync(
            Protocol.FileChangeEvent,
            new FileChangeEvent { Path = @"C:\b.txt", Kind = "modify" });
        await server.SendResultAsync(afterRequest.Id, new HealthResult { Ok = true, ProtocolVersion = 1 });
        await after;

        Assert.Equal([@"C:\a.txt"], seen);
    }

    [Fact]
    public async Task BinaryNotifications_DeliverFileChangeAndProgress()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var changes = new List<FileChangeEvent>();
        var progress = new List<ProgressUpdate>();
        using var changeSubscription = client.On<FileChangeEvent>(Protocol.FileChangeEvent, changes.Add);
        using var progressSubscription = client.On<ProgressUpdate>(Protocol.OperationProgressEvent, progress.Add);

        var invoke = client.HealthAsync();
        var request = await server.ReadRequestAsync();
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeFileChange(
            new FileChangeEvent { Path = @"C:\a.txt", Kind = "modify" }));
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeProgressUpdate(
            new ProgressUpdate
            {
                OperationId = "op_1",
                OperationType = "copy",
                Current = 4,
                Total = 8,
                CurrentFiles = 1,
                TotalFiles = 2,
                CurrentItem = @"C:\a.txt",
                Status = "running",
                Transferred = 3,
            }));
        await server.SendResultAsync(request.Id, new HealthResult { Ok = true, ProtocolVersion = 1 });
        await invoke;

        Assert.Single(changes);
        Assert.Equal(@"C:\a.txt", changes[0].Path);
        Assert.Single(progress);
        Assert.Equal("op_1", progress[0].OperationId);
        Assert.Equal(8ul, progress[0].Total);
        Assert.Equal(3ul, progress[0].Transferred);
    }

    [Fact]
    public async Task SearchFiles_StreamsBatchesCompletionAndUnsubscribes()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var batches = new List<SearchResult[]>();
        var completions = new List<int>();
        var search = client.SearchFilesAsync(
            new SearchOptions
            {
                Query = "alpha",
                SearchPath = @"C:\Users\Public",
                SearchId = "search-test",
                MaxResults = 10,
            },
            batches.Add,
            completions.Add);

        var request = await server.ReadRequestAsync();
        Assert.Equal(Protocol.SearchFilesMethod, request.Method);
        var parameters = Assert.IsType<JsonElement>(request.Params);
        var options = parameters.GetProperty("options");
        Assert.Equal(@"C:\Users\Public", options.GetProperty("search_path").GetString());
        Assert.Equal("search-test", options.GetProperty("search_id").GetString());

        await server.SendNotificationAsync(
            Protocol.SearchResultsBatchEvent,
            new SearchResultsBatchEvent
            {
                SearchId = "search-test",
                Results =
                [
                    new SearchResult { Name = "alpha.txt", Path = @"C:\Users\Public\alpha.txt" },
                ],
            });
        await server.SendNotificationAsync(
            Protocol.SearchCompleteEvent,
            new SearchCompleteEvent { SearchId = "search-test", Count = 1 });
        await server.SendResultAsync(
            request.Id,
            new[]
            {
                new SearchResult { Name = "alpha.txt", Path = @"C:\Users\Public\alpha.txt" },
            });

        var results = await search;
        Assert.Single(results);
        Assert.Single(batches);
        Assert.Equal([1], completions);

        var after = client.HealthAsync();
        var afterRequest = await server.ReadRequestAsync();
        await server.SendNotificationAsync(
            Protocol.SearchResultsBatchEvent,
            new SearchResultsBatchEvent
            {
                SearchId = "old-search",
                Results =
                [
                    new SearchResult { Name = "beta.txt", Path = @"C:\Users\Public\beta.txt" },
                ],
            });
        await server.SendNotificationAsync(
            Protocol.SearchCompleteEvent,
            new SearchCompleteEvent { SearchId = "old-search", Count = 2 });
        await server.SendResultAsync(afterRequest.Id, new HealthResult { Ok = true, ProtocolVersion = 1 });
        await after;

        Assert.Single(batches);
        Assert.Equal([1], completions);
    }

    [Fact]
    public async Task BinarySearchFiles_StreamsBatchesAndResult()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var batches = new List<SearchResult[]>();
        var search = client.SearchFilesAsync(
            new SearchOptions
            {
                Query = "alpha",
                SearchPath = @"C:\Users\Public",
                SearchId = "search-test",
            },
            batches.Add);

        var request = await server.ReadRequestAsync();
        var result = new SearchResult
        {
            Name = "alpha.txt",
            Path = @"C:\Users\Public\alpha.txt",
            Extension = "txt",
            MatchType = "name",
            Modified = "2026-08-25 12:00",
        };
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeSearchResultsBatch("search-test", [result]));
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeSearchResultsResult(request.Id, [result]));

        var results = await search;
        Assert.Single(batches);
        Assert.Equal("alpha.txt", batches[0][0].Name);
        Assert.Single(results);
        Assert.Equal(@"C:\Users\Public\alpha.txt", results[0].Path);
    }

    [Fact]
    public async Task SearchOrderJoinsOnlyThisSearchAcrossBinaryAndJsonBatches()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var options = new SearchOptions { Query = "x", SearchId = "order", SearchPath = @"C:\data", MaxResults = 250_000 };
        var search = client.SearchFilesAsync(options, batch => batch[0].Name = "changed by the callback");
        var request = await server.ReadRequestAsync();
        Assert.True(Assert.IsType<JsonElement>(request.Params).GetProperty("stream_order").GetBoolean());
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeSearchResultsBatch("order",
            [new() { Name = "x2.txt" }, new() { Name = "x1.txt" }]));
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeSearchResultsBatch("elsewhere", [new() { Name = "wrong" }]));
        await server.SendNotificationAsync(Protocol.SearchResultsBatchEvent, new SearchResultsBatchEvent
        {
            SearchId = "order", Results = [new() { Name = "xyz", IsDir = true }],
        });
        await server.SendNotificationAsync(Protocol.SearchCompleteEvent,
            new SearchCompleteEvent { SearchId = "order", Count = 3, Unreadable = 1 });
        await server.SendResultAsync(request.Id, new { order = new[] { 2, 1, 0 } });
        var sorted = await search;
        Assert.Equal(["xyz", "x1.txt", "x2.txt"], sorted.Select(row => row.Name));
        Assert.True(sorted[0].IsDir);
        Assert.Equal(1, options.Coverage!.Unreadable);
    }

    [Theory]
    [InlineData(0, 0, 2)]
    [InlineData(0, -1, 2)]
    [InlineData(0, 2, 2)]
    [InlineData(0, 1, 3)]
    [InlineData(0, 1, -1)]
    public async Task SearchWithMissingOrDuplicateRowsIsNeverPresentedAsComplete(int a, int b, int count)
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var search = client.SearchFilesAsync(new SearchOptions { SearchId = "invalid" }, _ => { });
        var request = await server.ReadRequestAsync();
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeSearchResultsBatch("invalid",
            [new() { Name = "alpha" }, new() { Name = "beta" }]));
        if (count >= 0) await server.SendNotificationAsync(Protocol.SearchCompleteEvent,
            new SearchCompleteEvent { SearchId = "invalid", Count = count });
        await server.SendResultAsync(request.Id, new { order = new[] { a, b } });
        await Assert.ThrowsAsync<IpcException>(() => search);
    }

    [Fact]
    public async Task ReusingReceiveStoragePreservesBinaryAndJsonResultsAcrossMixedFrameSizes()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var saved = new List<(byte Value, byte[] Bytes, JsonElement Json)>();
        foreach (var length in new[] { 102400, 105000, 101000, 120, 1050000, 110000 })
        {
            var value = (byte)('A' + saved.Count);
            var single = client.GenerateThumbnailAsync(@"C:\photos\item.jpg", 128, ct);
            var request = await server.ReadRequestAsync(ct);
            var bytes = new byte[length];
            Array.Fill(bytes, value);
            await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeThumbnailResult(request.Id, bytes), ct);
            var image = await single;
            Assert.Equal(length, image.Length);
            var pending = client.InvokeAsync<JsonElement>("fixture", new { }, ct);
            var next = await server.ReadRequestAsync(ct);
            await server.SendResultAsync(next.Id, new { label = new string((char)value, length) }, ct);
            saved.Add((value, image, await pending));
        }
        foreach (var (value, bytes, json) in saved)
        {
            Assert.False(bytes.AsSpan().ContainsAnyExcept(value));
            Assert.Equal(new string((char)value, bytes.Length), json.GetProperty("label").GetString());
        }
    }

    [Fact]
    public async Task BinaryThumbnailResponses_ResolvePendingCalls()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var single = client.GenerateThumbnailAsync(@"C:\img\a.jpg", 128);
        var singleRequest = await server.ReadRequestAsync();
        var bytes = System.Text.Encoding.UTF8.GetBytes("abc123");
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeThumbnailResult(singleRequest.Id, bytes));
        Assert.Equal(bytes, await single);

        var batch = client.GenerateThumbnailsAsync([@"C:\img\a.jpg"], 128);
        var batchRequest = await server.ReadRequestAsync();
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeThumbnailResultsResult(
            batchRequest.Id,
            [new ThumbnailResult { Path = @"C:\img\a.jpg", Data = bytes }]));

        var results = await batch;
        Assert.Single(results);
        Assert.Equal(bytes, results[0].Data);
    }

    [Fact]
    public async Task DriveListMethods_UseFullAndLightModes()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var full = client.ListDrivesAsync();
        var fullRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.ListDrivesMethod, fullRequest.Method);
        var fullParams = Assert.IsType<JsonElement>(fullRequest.Params);
        Assert.False(fullParams.TryGetProperty("mode", out _));
        await server.SendResultAsync(
            fullRequest.Id,
            new[]
            {
                new DriveInfo
                {
                    Name = "Windows (C:)",
                    Path = @"C:\",
                    DriveType = "Fixed",
                    DriveStatus = "available",
                },
            });
        Assert.Equal("Windows (C:)", Assert.Single(await full).Name);

        var light = client.ListDrivesLightAsync();
        var lightRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.ListDrivesMethod, lightRequest.Method);
        var lightParams = Assert.IsType<JsonElement>(lightRequest.Params);
        Assert.Equal("light", lightParams.GetProperty("mode").GetString());
        await server.SendResultAsync(
            lightRequest.Id,
            new[]
            {
                new DriveInfo
                {
                    Name = "Team Share (Z:)",
                    Path = @"Z:\",
                    DriveType = "Network",
                    DriveStatus = "unknown",
                },
            });
        Assert.Equal("unknown", Assert.Single(await light).DriveStatus);

        var single = client.ListDriveAsync(@"X:\");
        var singleRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.ListDrivesMethod, singleRequest.Method);
        var singleParams = Assert.IsType<JsonElement>(singleRequest.Params);
        Assert.Equal("drive", singleParams.GetProperty("mode").GetString());
        Assert.Equal(@"X:\", singleParams.GetProperty("path").GetString());
        await server.SendResultAsync(
            singleRequest.Id,
            new[]
            {
                new DriveInfo
                {
                    Name = "Team Share (X:)",
                    Path = @"X:\",
                    DriveType = "Network",
                    DriveStatus = "available",
                },
            });
        Assert.Equal("available", Assert.Single(await single).DriveStatus);
    }

    [Fact]
    public async Task WatchAndSearchCancellation_UseNamedMethods()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var watch = client.WatchDirectoryAsync(@"C:\Users\Public");
        var watchRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.WatchDirectoryMethod, watchRequest.Method);
        await server.SendResultAsync(watchRequest.Id, null);
        await watch;

        var cancel = client.CancelSearchAsync("search-test");
        var cancelRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.CancelSearchMethod, cancelRequest.Method);
        var cancelParams = Assert.IsType<JsonElement>(cancelRequest.Params);
        Assert.Equal("search-test", cancelParams.GetProperty("searchId").GetString());
        await server.SendResultAsync(cancelRequest.Id, null);
        await cancel;

        var unwatch = client.UnwatchDirectoryAsync();
        var unwatchRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.UnwatchDirectoryMethod, unwatchRequest.Method);
        await server.SendResultAsync(unwatchRequest.Id, null);
        await unwatch;
    }

    [Fact]
    public async Task SettingsMethods_UseContractNamesAndCasing()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var get = client.GetDbSettingAsync("winui.workspace.layout.v1");
        var getRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.GetDbSettingMethod, getRequest.Method);
        var getParams = Assert.IsType<JsonElement>(getRequest.Params);
        Assert.Equal("winui.workspace.layout.v1", getParams.GetProperty("key").GetString());
        await server.SendResultAsync(getRequest.Id, "{\"version\":1}");
        Assert.Equal("{\"version\":1}", await get);

        var missing = client.GetDbSettingAsync("missing");
        var missingRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.GetDbSettingMethod, missingRequest.Method);
        await server.SendResultAsync(missingRequest.Id, null);
        Assert.Null(await missing);

        var batch = client.GetDbSettingsAsync(["theme", "missing"]);
        var batchRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.GetDbSettingsMethod, batchRequest.Method);
        var batchParams = Assert.IsType<JsonElement>(batchRequest.Params);
        Assert.Equal(
            ["theme", "missing"],
            batchParams.GetProperty("keys").EnumerateArray().Select(item => item.GetString()!).ToArray());
        await server.SendResultAsync(
            batchRequest.Id,
            new Dictionary<string, string?>
            {
                ["theme"] = "dark",
                ["missing"] = null,
            });
        var batchResult = await batch;
        Assert.Equal("dark", batchResult["theme"]);
        Assert.Null(batchResult["missing"]);

        var set = client.SetDbSettingAsync("winui.workspace.layout.v1", "{\"version\":1}");
        var setRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.SetDbSettingMethod, setRequest.Method);
        var setParams = Assert.IsType<JsonElement>(setRequest.Params);
        Assert.Equal("winui.workspace.layout.v1", setParams.GetProperty("key").GetString());
        Assert.Equal("{\"version\":1}", setParams.GetProperty("value").GetString());
        await server.SendResultAsync(setRequest.Id, null);
        await set;
    }

    [Fact]
    public async Task InspectionMethods_UseContractNamesAndCasing()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var preview = client.ReadFilePreviewAsync(@"C:\Users\Public\notes.txt", 2048);
        var previewRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.ReadFilePreviewMethod, previewRequest.Method);
        var previewParams = Assert.IsType<JsonElement>(previewRequest.Params);
        Assert.Equal(@"C:\Users\Public\notes.txt", previewParams.GetProperty("path").GetString());
        Assert.Equal(2048ul, previewParams.GetProperty("maxSize").GetUInt64());
        await server.SendResultAsync(previewRequest.Id, new FilePreview
        {
            FileType = "text",
            MimeType = "text/plain",
            Content = "hello",
            Encoding = "utf-8",
            Size = 5,
        });
        Assert.Equal("hello", (await preview).Content);

        var compare = client.CompareFilesAsync(@"C:\left.txt", @"C:\right.txt");
        var compareRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.CompareFilesMethod, compareRequest.Method);
        var compareParams = Assert.IsType<JsonElement>(compareRequest.Params);
        Assert.Equal(@"C:\left.txt", compareParams.GetProperty("pathA").GetString());
        Assert.Equal(@"C:\right.txt", compareParams.GetProperty("pathB").GetString());
        await server.SendResultAsync(compareRequest.Id, new FileComparison
        {
            LeftPath = @"C:\left.txt",
            RightPath = @"C:\right.txt",
            LeftName = "left.txt",
            RightName = "right.txt",
            Identical = false,
            Added = 1,
            Rows =
            [
                new DiffRow { Kind = "added", RightLine = 1, RightText = "hello" },
            ],
        });
        var comparison = await compare;
        Assert.False(comparison.Identical);
        Assert.Single(comparison.Rows);

        var checksum = client.ComputeChecksumAsync(@"C:\left.txt");
        var checksumRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.ComputeChecksumMethod, checksumRequest.Method);
        await server.SendResultAsync(checksumRequest.Id, new Checksums
        {
            Md5 = "md5",
            Sha1 = "sha1",
            Sha256 = "sha256",
        });
        Assert.Equal("sha256", (await checksum).Sha256);
    }

    [Fact]
    public async Task ArchiveMethods_UseContractNamesAndCasing()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var list = client.ListArchiveAsync(@"C:\pack.zip");
        var listRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.ListArchiveMethod, listRequest.Method);
        var listParams = Assert.IsType<JsonElement>(listRequest.Params);
        Assert.Equal(@"C:\pack.zip", listParams.GetProperty("path").GetString());
        await server.SendResultAsync(listRequest.Id, new ArchiveInfo
        {
            Path = @"C:\pack.zip",
            Format = "zip",
            Entries =
            [
                new ArchiveEntry { Name = "notes.txt", Path = "notes.txt", Size = 5, CompressedSize = 4 },
            ],
            TotalSize = 5,
            CompressedSize = 4,
        });
        Assert.Equal("zip", (await list).Format);

        var capabilities = client.GetArchiveCapabilitiesAsync();
        var capabilitiesRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.GetArchiveCapabilitiesMethod, capabilitiesRequest.Method);
        await server.SendResultAsync(capabilitiesRequest.Id, new ArchiveCapabilities
        {
            Formats =
            [
                new ArchiveFormatCapability
                {
                    Format = "rar",
                    Extension = ".rar",
                    CanList = true,
                    CanExtract = true,
                    CanCreate = false,
                    CanModify = false,
                    Engine = "built-in-unrar",
                    Note = "read only",
                },
            ],
        });
        Assert.False((await capabilities).Formats[0].CanCreate);

        var extract = client.ExtractArchiveAsync(@"C:\pack.zip", @"C:\out", operationId: "archive-1");
        var extractRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.ExtractArchiveMethod, extractRequest.Method);
        var extractParams = Assert.IsType<JsonElement>(extractRequest.Params);
        Assert.Equal(@"C:\pack.zip", extractParams.GetProperty("archivePath").GetString());
        Assert.Equal(@"C:\out", extractParams.GetProperty("destination").GetString());
        Assert.Equal("archive-1", extractParams.GetProperty("operationId").GetString());
        await server.SendResultAsync(extractRequest.Id, null);
        await extract;

        var create = client.CreateArchiveAsync([@"C:\a.txt"], @"C:\pack.zip", "zip", compression: "fast");
        var createRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.CreateArchiveMethod, createRequest.Method);
        var createParams = Assert.IsType<JsonElement>(createRequest.Params);
        Assert.Equal(@"C:\pack.zip", createParams.GetProperty("archivePath").GetString());
        Assert.Equal("zip", createParams.GetProperty("format").GetString());
        Assert.Equal("fast", createParams.GetProperty("compression").GetString());
        Assert.Equal(@"C:\a.txt", createParams.GetProperty("paths")[0].GetString());
        await server.SendResultAsync(createRequest.Id, null);
        await create;
    }

    [Fact]
    public async Task Cancellation_AbandonsAwaitWithoutSendingCancel()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        using var cancelled = new CancellationTokenSource();
        var invoke = client.GetHomeDirAsync(cancelled.Token);
        var request = await server.ReadRequestAsync();
        Assert.Equal(Protocol.GetHomeDirMethod, request.Method);

        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => invoke);
        Assert.Equal(0, client.InFlightCount);

        await server.SendResultAsync(request.Id, @"C:\Users\test");

        var next = client.GetAppVersionAsync();
        var nextRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.GetAppVersionMethod, nextRequest.Method);
        Assert.NotEqual(request.Id, nextRequest.Id);
        await server.SendResultAsync(nextRequest.Id, "1.0.1");
        Assert.Equal("1.0.1", await next);
    }

    /// <summary>
    /// A call can be cancelled while it still waits for its turn to write, behind a large request the service
    /// is slow to read. It ends then, and it is never sent: the service would run a request nobody waits for.
    /// </summary>
    [Fact]
    public async Task ACallCancelledWhileItWaitsToWrite_EndsAtOnceAndIsNeverSent()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        // Larger than the pipe holds: the write stays under way until the server reads.
        var large = client.InvokeAsync<string>("copy_entry", new { blob = new string('x', 16 * 1024 * 1024) });
        await Task.Delay(100);
        using var cancelled = new CancellationTokenSource();
        var waiting = client.GetHomeDirAsync(cancelled.Token);
        await Task.Delay(100);

        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(5)));

        var largeRequest = await server.ReadRequestAsync();
        Assert.Equal("copy_entry", largeRequest.Method);
        var next = client.GetAppVersionAsync();
        var nextRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.GetAppVersionMethod, nextRequest.Method);
        await server.SendResultAsync(nextRequest.Id, "1.0.1");
        Assert.Equal("1.0.1", await next);
        await server.SendResultAsync(largeRequest.Id, "done");
        Assert.Equal("done", await large);
    }

    [Fact]
    public async Task TypedErrors_PreserveCodeAndMessage()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var conflict = client.InvokeAsync<string>("copy_entry", new { });
        var conflictRequest = await server.ReadRequestAsync();
        await server.SendErrorAsync(
            conflictRequest.Id,
            Protocol.ErrApplication,
            "CONFLICT: destination already exists: C:\\dest\\copy.txt");
        var conflictError = await Assert.ThrowsAsync<IpcException>(() => conflict);
        Assert.True(conflictError.IsConflict);
        Assert.Equal(Protocol.ErrApplication, conflictError.Code);
        Assert.StartsWith("CONFLICT:", conflictError.Message, StringComparison.Ordinal);

        var hostOwned = client.SelectDirectoryAsync();
        var hostRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.SelectDirectoryMethod, hostRequest.Method);
        await server.SendErrorAsync(hostRequest.Id, Protocol.ErrHostOwned, "HOST_OWNED: select_directory");
        var hostError = await Assert.ThrowsAsync<IpcException>(() => hostOwned);
        Assert.True(hostError.IsHostOwned);
        Assert.Equal(Protocol.ErrHostOwned, hostError.Code);
    }

    [Fact]
    public async Task TypedErrors_PreserveStructuredData()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var copy = client.CopyWithProgressAsync(
            [@"C:\a.txt"],
            @"C:\dest",
            "op-test",
            "skip");
        var request = await server.ReadRequestAsync();
        await server.SendErrorAsync(
            request.Id,
            Protocol.ErrApplication,
            "copy failed",
            new
            {
                operation_id = "op-test",
                status = "failed",
                committed = new[] { new { source = @"C:\a.txt", destination = @"C:\dest\a.txt" } },
                skipped = Array.Empty<object>(),
                failed = new[] { new { source = @"C:\b.txt", error = "missing" } },
                pending = new[] { @"C:\c.txt" },
            });

        var error = await Assert.ThrowsAsync<IpcException>(() => copy);
        Assert.NotNull(error.ErrorData);
        Assert.Equal("op-test", error.ErrorData.Value.GetProperty("operation_id").GetString());
        Assert.Equal(@"C:\dest\a.txt", error.ErrorData.Value.GetProperty("committed")[0].GetProperty("destination").GetString());
    }

    [Theory]
    [InlineData("bad code", "error")]
    [InlineData(-1, 17)]
    public async Task MalformedErrorFailsOnlyItsRequest(object code, object message)
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var first = client.GetHomeDirAsync();
        var request = await server.ReadRequestAsync();
        var second = client.GetHomeDirAsync();
        var other = await server.ReadRequestAsync();

        Task SendMalformed(int id) => server.SendBinaryFrameAsync(
            JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id, error = new { code, message } }));
        await SendMalformed(-1);
        await SendMalformed(request.Id);
        await SendMalformed(request.Id);
        await server.SendResultAsync(other.Id, "home");

        var failure = await Assert.ThrowsAsync<IpcException>(() => first.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(IpcErrorKind.Parse, failure.Kind);
        Assert.Equal("home", await second.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(client.IsConnected);
        Assert.Equal(0, client.InFlightCount);
    }

    [Fact]
    public async Task Disconnect_FailsInFlightAndRaisesEvent()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;

        var disconnected = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += (_, error) => disconnected.TrySetResult(error);

        var invoke = client.GetHomeDirAsync();
        _ = await server.ReadRequestAsync();
        await server.DisposeAsync();

        var error = await Assert.ThrowsAsync<IpcException>(() => invoke);
        Assert.Equal(IpcErrorKind.Transport, error.Kind);
        Assert.False(client.IsConnected);
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await client.DisposeAsync();
    }

    /// <summary>
    /// The loop that reads replies ends on a frame it cannot read, and the pipe stays open. A call let in at
    /// that moment had its request written and nothing left to answer it: with no token it waited until the
    /// client was disposed. The moment is a few instructions wide, so callers are kept at it over many rounds.
    /// </summary>
    [Fact]
    public async Task ACallMadeAsTheReadLoopEnds_IsFailedAndNotLeftWaiting()
    {
        for (var round = 0; round < 150; round++)
        {
            var (server, client) = await FakeIpcServer.ConnectAsync();
            await using var serverLifetime = server;
            try
            {
                _ = DropRequestsAsync(server);
                var callers = Enumerable.Range(0, 4)
                    .Select(_ => Task.Run(() =>
                    {
                        var calls = new List<Task>();
                        while (client.IsConnected && calls.Count < 20_000)
                        {
                            calls.Add(client.GetHomeDirAsync());
                        }

                        return calls;
                    }))
                    .ToArray();
                SpinWait.SpinUntil(() => client.InFlightCount > 0, TimeSpan.FromSeconds(5));
                await server.SendBinaryFrameAsync("not a frame"u8.ToArray());

                var calls = (await Task.WhenAll(callers)).SelectMany(made => made).ToArray();
                var settled = Task.WhenAll(calls.Select(async call =>
                {
                    try
                    {
                        await call;
                    }
                    catch (IpcException)
                    {
                    }
                }));
                Assert.True(
                    settled == await Task.WhenAny(settled, Task.Delay(TimeSpan.FromSeconds(5))),
                    $"round {round}: {calls.Count(call => !call.IsCompleted)} of {calls.Length} calls were left waiting");
            }
            finally
            {
                await client.DisposeAsync();
            }
        }

        static async Task DropRequestsAsync(FakeIpcServer server)
        {
            try
            {
                while (true)
                {
                    _ = await server.ReadRequestAsync();
                }
            }
            catch
            {
                // The server was closed.
            }
        }
    }

    [Fact]
    public async Task ShutdownAndShowMainWindow_AcceptNullResult()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var shutdown = client.ShutdownAsync();
        var shutdownRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.ShutdownMethod, shutdownRequest.Method);
        await server.SendResultAsync(shutdownRequest.Id, null);
        await shutdown;

        var show = client.ShowMainWindowAsync();
        var showRequest = await server.ReadRequestAsync();
        Assert.Equal(Protocol.ShowMainWindowMethod, showRequest.Method);
        await server.SendResultAsync(showRequest.Id, null);
        await show;
    }

    private static CancellationToken TestToken() => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    [Fact]
    public async Task InboundRequest_DispatchesToHandlerAndReplies()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var ct = TestToken();

        string? received = null;
        using var sub = client.OnRequest("host.log", (p, _) =>
        {
            received = p.GetProperty("message").GetString();
            return Task.FromResult<object?>(new { ok = true });
        });

        await server.SendRequestAsync(7, "host.log", new { message = "hi" }, ct);
        var response = await server.ReadResponseAsync(ct);

        Assert.Equal("hi", received);
        Assert.Equal(7, response.GetProperty("id").GetInt32());
        Assert.Equal("2.0", response.GetProperty("jsonrpc").GetString());
        Assert.True(response.GetProperty("result").GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task InboundRequest_UnknownMethod_RepliesMethodNotFound()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var ct = TestToken();

        await server.SendRequestAsync(3, "host.nope", new { }, ct);
        var response = await server.ReadResponseAsync(ct);

        Assert.Equal(3, response.GetProperty("id").GetInt32());
        var error = response.GetProperty("error");
        Assert.Equal(Protocol.ErrMethodNotFound, error.GetProperty("code").GetInt32());
        Assert.Equal("Unknown host method 'host.nope'.", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task InboundRequest_HandlerThrowsIpcException_RepliesWithItsCode()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var ct = TestToken();

        using var sub = client.OnRequest("host.fail", (_, _) => throw new IpcException(-32001, "nope"));

        await server.SendRequestAsync(4, "host.fail", new { }, ct);
        var response = await server.ReadResponseAsync(ct);

        var error = response.GetProperty("error");
        Assert.Equal(-32001, error.GetProperty("code").GetInt32());
        Assert.Equal("nope", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task InboundRequest_HandlerThrows_RepliesInternalError()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var ct = TestToken();

        using var sub = client.OnRequest("host.boom", (_, _) => throw new InvalidOperationException("kaput"));

        await server.SendRequestAsync(5, "host.boom", new { }, ct);
        var response = await server.ReadResponseAsync(ct);

        var error = response.GetProperty("error");
        Assert.Equal(Protocol.ErrInternal, error.GetProperty("code").GetInt32());
        Assert.Equal("kaput", error.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Notification_WithoutId_StillDispatchesToOn()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var ct = TestToken();

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = client.On<JsonElement>("evt.ping", p => tcs.TrySetResult(p.GetProperty("v").GetString()!));

        await server.SendNotificationAsync("evt.ping", new { v = "x" }, ct);

        Assert.Equal("x", await tcs.Task.WaitAsync(ct));
    }

    [Fact]
    public async Task InboundRequest_DoesNotBlockConcurrentOutboundCall()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var ct = TestToken();

        var gate = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sub = client.OnRequest("host.slow", (_, _) => gate.Task);

        await server.SendRequestAsync(9, "host.slow", new { }, ct);

        var health = client.HealthAsync(ct);
        var healthRequest = await server.ReadRequestAsync(ct);
        await server.SendResultAsync(healthRequest.Id, new HealthResult { Ok = true, ProtocolVersion = 1, AppVersion = "1" });
        Assert.True((await health.WaitAsync(ct)).Ok);

        gate.SetResult(new { done = true });
        var response = await server.ReadResponseAsync(ct);
        Assert.Equal(9, response.GetProperty("id").GetInt32());
        Assert.True(response.GetProperty("result").GetProperty("done").GetBoolean());
    }

    [Fact]
    public async Task InboundRequest_NullResult_ReplyContainsExplicitNullResult()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;
        var ct = TestToken();

        using var sub = client.OnRequest("host.log", (_, _) => Task.FromResult<object?>(null));

        await server.SendRequestAsync(11, "host.log", new { }, ct);
        var response = await server.ReadResponseAsync(ct);

        Assert.Equal(11, response.GetProperty("id").GetInt32());
        Assert.True(response.TryGetProperty("result", out var result));
        Assert.Equal(JsonValueKind.Null, result.ValueKind);
    }
}
