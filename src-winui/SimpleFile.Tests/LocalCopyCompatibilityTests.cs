using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [LocalCopyServiceTheory]
    [InlineData(4)]
    public async Task SimultaneousFreezeAndSubmitLeaveOneOutcomeOrAnUntouchedProposal(int rounds)
    {
        var f = new ProfileFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var published = await WithServiceAsync(f.Profile, Guid.NewGuid(), null, async client =>
        {
            var open = await client.GetLocalCopyAdmissionAsync(ct);
            for (var n = 0; n < rounds; n++)
            {
                var name = $"race-{n}.bin";
                var id = f.Reserve(name);
                var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                async Task<LocalCopyReceipt?> SubmitAsync()
                {
                    await start.Task;
                    try { return await f.Submit(client, id, name, ct); }
                    catch (IpcException error) when (error.Kind == IpcErrorKind.Application)
                    {
                        Assert.Contains("frozen", error.Message, StringComparison.OrdinalIgnoreCase);
                        return null;
                    }
                }
                async Task<LocalCopyAdmission> FreezeAsync()
                {
                    await start.Task;
                    return await client.SetLocalCopyAdmissionAsync(open.Epoch, Guid.NewGuid().ToString("N"),
                        open.Version, true, ct);
                }

                var submit = SubmitAsync();
                var freeze = FreezeAsync();
                start.SetResult();
                await Task.WhenAll(submit, freeze);
                var receipt = await submit;
                var frozen = await freeze;
                Assert.True(frozen.Frozen);
                Assert.True((await client.GetLocalCopyAdmissionAsync(ct)).Drained);
                var snapshot = await client.GetLocalCopySnapshotAsync(id.ToString("N"), ct);
                if (receipt is null)
                {
                    Assert.Equal("proposed", snapshot.State);
                    Assert.Equal(0, snapshot.HighWater);
                    Assert.Null(snapshot.Receipt);
                    Assert.False(File.Exists(f.Output(name)));
                    await Assert.ThrowsAsync<IpcException>(() => f.Submit(client, id, name, ct));
                }
                else
                {
                    Assert.Equal("completed", receipt.Status);
                    Assert.Equal(receipt, snapshot.Receipt);
                    Assert.Equal(Hash(f.Input(name)), Hash(f.Output(name)));
                }

                open = await client.SetLocalCopyAdmissionAsync(frozen.Epoch, Guid.NewGuid().ToString("N"),
                    frozen.Version, false, ct);
                var settled = await f.Submit(client, id, name, ct);
                if (receipt is not null) Assert.Equal(receipt, settled);
                Assert.Equal("completed", settled.Status);
                Assert.Equal(Hash(f.Input(name)), Hash(f.Output(name)));
            }
            Assert.Equal(2L * rounds, (await client.GetLocalCopyPageAsync("", 0, 0, 64, ct)).HighWater);
        }, ct, shared: true);
        Assert.Equal(rounds, published);
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData("shared-v1")]
    public async Task ASecondSharedOwnerAndALegacyServiceCannotEnterTheLiveProfile(string binding)
    {
        var f = new ProfileFixture();
        const string name = "owner.bin";
        var id = f.Reserve(name);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var published = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            var start = StartInfo(f.Profile, id, null, $"SumaFile.CopyTest.{Guid.NewGuid():N}");
            start.Environment["SUMAFILE_COPY_PILOT_ID"] = binding;
            using var job = JobObject.CreateKillOnCloseOnly();
            using var rival = Process.Start(start)!;
            job.Assign(rival);
            rival.StandardInput.Close();
            await rival.WaitForExitAsync(ct);
            Assert.Equal(1, rival.ExitCode);
            Assert.Contains("Cannot claim local copy profile", await rival.StandardError.ReadToEndAsync(ct));
            // With an owner running, process-wide exclusion precedes even
            // the on-disk marker check covered by the offline launch tests.
            await AssertLaunchRefusedAsync(f.Profile, "Cannot join SumaFile writer mode", ct, legacy: true);

            Assert.Equal(0, (await client.GetLocalCopyPageAsync("", 0, 0, 1, ct)).HighWater);
            Assert.False(File.Exists(f.Output(name)));
            Assert.Equal("completed", (await f.Submit(client, id, name, ct)).Status);
        }, ct, shared: true);
        Assert.Equal(1, published);
        Assert.Equal(Hash(f.Input(name)), Hash(f.Output(name)));
        Directory.Delete(f.Root, recursive: true);
    }

    [LocalCopyServiceTheory]
    [InlineData(Protocol.CopyWithProgressMethod)]
    [InlineData(Protocol.MoveWithProgressMethod)]
    public async Task SharedPilotRejectsLegacyTransferFramesBeforeDispatch(string method)
    {
        var f = new ProfileFixture();
        const string name = "framed.bin";
        var id = f.Reserve(name);
        var original = Hash(f.Input(name));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        var pipeName = $"SumaFile.CopyTest.{Guid.NewGuid():N}";
        var start = StartInfo(f.Profile, id, null, pipeName);
        start.Environment["SUMAFILE_COPY_PILOT_ID"] = "shared-v1";
        using var job = JobObject.CreateKillOnCloseOnly();
        using var process = Process.Start(start)!;
        job.Assign(process);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await process.StandardInput.WriteLineAsync(secret);
        process.StandardInput.Close();

        // The typed client respects the advertised capabilities. Exercise the
        // server's independent check with a complete legacy frame on the pipe.
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(10_000, ct);
        BackendSession.RequireServer(BackendSession.ServerProcessId(pipe), process.Id);
        var hello = new JsonRpcRequest
        {
            Id = 1, Method = Protocol.HandshakeMethod, Params = new HandshakeParams { AuthToken = secret },
        };
        await pipe.WriteAsync(FrameCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(hello)), ct);
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, ct);
        var reply = new byte[FrameCodec.DecodeLength(header)];
        await pipe.ReadExactlyAsync(reply, ct);
        var capabilities = JsonSerializer.Deserialize<JsonElement>(reply).GetProperty("result");
        Assert.False(capabilities.GetProperty("transferRequestFrames").GetBoolean());

        var transfer = new JsonRpcRequest
        {
            Id = 2, Method = method,
            Params = new
            {
                sources = new[] { f.Input(name) }, destination = Path.GetDirectoryName(f.Output(name)),
                operationId = id.ToString("N"), conflictAction = "error",
            },
        };
        var frame = Assert.Single(FrameCodec.EncodeTransferRequest(JsonSerializer.SerializeToUtf8Bytes(transfer)));
        await pipe.WriteAsync(frame, ct);
        await process.WaitForExitAsync(ct);
        Assert.Equal(1, process.ExitCode);
        Assert.Contains("refuses framed legacy transfers", await stderr);
        Assert.Equal(original, Hash(f.Input(name)));
        Assert.False(File.Exists(f.Output(name)));
        var published = await WithServiceAsync(f.Profile, id, null, async client =>
        {
            Assert.Equal("proposed", (await client.GetLocalCopySnapshotAsync(id.ToString("N"), ct)).State);
            Assert.Equal(0, (await client.GetLocalCopyPageAsync("", 0, 0, 1, ct)).HighWater);
        }, ct, shared: true);
        Assert.Equal(0, published);
        Directory.Delete(f.Root, recursive: true);
    }
}
