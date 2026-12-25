using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using SimpleFile.Core;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool PeekNamedPipe(SafePipeHandle pipe, IntPtr buffer, uint size,
        IntPtr read, out uint available, IntPtr left);

    [LocalCopyServiceTheory]
    [InlineData(512)]
    public async Task SharedCopyCommitsWhileItsPipeReaderIsStalled(int requests)
    {
        var f = new ProfileFixture();
        const string name = "backpressure.bin";
        var id = f.Reserve(name);
        var operationId = id.ToString("N");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        var pipeName = $"SumaFile.CopyTest.{Guid.NewGuid():N}";
        var start = StartInfo(f.Profile, id, "hold-after-acceptance", pipeName);
        start.Environment["SUMAFILE_COPY_PILOT_ID"] = "shared-v1";
        start.Environment["SUMAFILE_COPY_PILOT_CUT_ID"] = operationId;
        using var job = JobObject.CreateKillOnCloseOnly();
        using var process = Process.Start(start)!;
        job.Assign(process);
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await process.StandardInput.WriteLineAsync(secret);
        process.StandardInput.Close();

        // NamedPipeJsonClient normally drains replies on a background task. Here the test
        // owns both halves of the pipe so no read starts between the handshake and commit.
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(10_000, ct);
        BackendSession.RequireServer(BackendSession.ServerProcessId(pipe), process.Id);

        ValueTask Send(int number, string method, object parameters) =>
            pipe.WriteAsync(FrameCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(
                new JsonRpcRequest { Id = number, Method = method, Params = parameters })), ct);

        async Task<JsonElement> Receive()
        {
            var header = new byte[4];
            await pipe.ReadExactlyAsync(header, ct);
            var bytes = new byte[FrameCodec.DecodeLength(header)];
            await pipe.ReadExactlyAsync(bytes, ct);
            var reply = JsonSerializer.Deserialize<JsonElement>(bytes);
            if (reply.TryGetProperty("error", out var error)) Assert.Fail(error.ToString());
            return reply;
        }

        async Task SendSnapshots()
        {
            for (var n = 0; n < requests; n++)
                await Send(n + 3, Protocol.GetLocalCopySnapshotMethod, new { operationId });
        }

        uint UnreadBytes()
        {
            if (!PeekNamedPipe(pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, out var available, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return available;
        }

        await Send(1, Protocol.HandshakeMethod, new HandshakeParams { AuthToken = secret, BinaryHotFrames = false });
        var handshake = await Receive();
        Assert.Equal(1, handshake.GetProperty("id").GetInt32());
        Assert.Equal(Protocol.PilotDomainMethodCount, handshake.GetProperty("result").GetProperty("methodCount").GetInt32());
        await Send(2, Protocol.SubmitLocalCopyMethod, new { operationId, source = f.Input(name), destination = f.Output(name) });
        var marker = Path.Combine(f.Profile, "acceptance.ready");
        while (!File.Exists(marker)) await Task.Delay(10, ct);

        // Wait for actual unread replies, not a particular OS pipe capacity or write timeout.
        // The sender itself can block when the service stops taking more requests.
        var threshold = Math.Clamp(pipe.InBufferSize / 2, 1, 32 * 1024);
        var sender = SendSnapshots();
        while (UnreadBytes() < threshold)
        {
            if (sender.IsFaulted) await sender;
            await Task.Delay(10, ct);
        }
        Assert.False(File.Exists(f.Output(name)));
        File.Delete(marker);
        var ticket = new TransferQueueStore(f.Profile).TicketPrefix(id) + ".queue";
        using (var db = new LocalDatabase(ticket, ct, readOnly: true))
        {
            while (db.Scalar("SELECT sequence FROM copy_attempt") == 1) await Task.Delay(10, ct);
            Assert.Equal(1, db.Scalar("SELECT count(*) FROM copy_attempt WHERE sequence=2 AND status='completed'"));
        }
        Assert.Equal(Hash(f.Input(name)), Hash(f.Output(name)));
        Assert.True(UnreadBytes() >= threshold);

        // Snapshot replies can complete out of order and can predate the terminal record.
        var pending = Enumerable.Range(2, requests + 1).ToHashSet();
        LocalCopyReceipt? published = null;
        while (pending.Count > 0)
        {
            var reply = await Receive();
            var number = reply.GetProperty("id").GetInt32();
            Assert.True(pending.Remove(number));
            var result = reply.GetProperty("result");
            if (number == 2)
                published = result.Deserialize<LocalCopyReceipt>();
            else
                LocalCopyPilot.ValidateSnapshot(id, result.Deserialize<LocalCopySnapshot>()!, null);
        }
        await sender;
        Assert.NotNull(published);
        Assert.Equal("completed", published.Status);
        await Send(requests + 3, Protocol.GetLocalCopyReceiptMethod, new { operationId });
        var durable = await Receive();
        Assert.Equal(requests + 3, durable.GetProperty("id").GetInt32());
        Assert.Equal(published, durable.GetProperty("result").Deserialize<LocalCopyReceipt>());
        await Send(requests + 4, Protocol.ShutdownMethod, new { });
        Assert.Equal(requests + 4, (await Receive()).GetProperty("id").GetInt32());
        await process.WaitForExitAsync(ct);
        Assert.True(process.ExitCode == 0, await stderr);
        Assert.Single((await stdout).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
            line => line == $"{operationId} after-promotion");
        Directory.Delete(f.Root, recursive: true);
    }
}
