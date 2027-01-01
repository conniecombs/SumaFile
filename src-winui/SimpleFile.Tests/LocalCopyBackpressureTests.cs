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

// NamedPipeJsonClient normally drains replies in the background. This test
// client can deliberately leave replies queued on a verified local server.
internal sealed class StalledCopyReader(string pipeName, CancellationToken ct) : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe = new(".", pipeName, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool PeekNamedPipe(SafePipeHandle pipe, IntPtr buffer, uint size,
        IntPtr read, out uint available, IntPtr left);

    internal async Task ConnectAsync(Process server, string token)
    {
        await _pipe.ConnectAsync(10_000, ct);
        BackendSession.RequireServer(BackendSession.ServerProcessId(_pipe), server.Id);
        Assert.False(server.HasExited);
        await SendAsync(1, Protocol.HandshakeMethod, new HandshakeParams { AuthToken = token, BinaryHotFrames = false });
        var handshake = await ReceiveAsync();
        Assert.Equal(1, handshake.GetProperty("id").GetInt32());
        Assert.Equal(Protocol.PilotDomainMethodCount, handshake.GetProperty("result").GetProperty("methodCount").GetInt32());
    }

    internal ValueTask SendAsync(int number, string method, object? parameters = null) =>
        _pipe.WriteAsync(FrameCodec.Encode(JsonSerializer.SerializeToUtf8Bytes(
            new JsonRpcRequest { Id = number, Method = method, Params = parameters })), ct);

    internal async Task<JsonElement> ReceiveAsync()
    {
        var header = new byte[4];
        await _pipe.ReadExactlyAsync(header, ct);
        var bytes = new byte[FrameCodec.DecodeLength(header)];
        await _pipe.ReadExactlyAsync(bytes, ct);
        var reply = JsonSerializer.Deserialize<JsonElement>(bytes);
        if (reply.TryGetProperty("error", out var error)) Assert.Fail(error.ToString());
        return reply;
    }

    internal async Task SendSnapshotsAsync(string operationId, int requests)
    {
        for (var n = 0; n < requests; n++)
            await SendAsync(n + 3, Protocol.GetLocalCopySnapshotMethod, new { operationId });
    }

    internal uint UnreadBytes()
    {
        if (!PeekNamedPipe(_pipe.SafePipeHandle, IntPtr.Zero, 0, IntPtr.Zero, out var available, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return available;
    }

    // The sender can block too. Observe real queued bytes without waiting
    // for every request to be written or assuming a fixed OS buffer size.
    internal async Task<int> WaitForBacklogAsync(Task sender)
    {
        var threshold = Math.Clamp(_pipe.InBufferSize / 2, 1, 32 * 1024);
        while (UnreadBytes() < threshold)
        {
            if (sender.IsFaulted || sender.IsCanceled) await sender;
            await Task.Delay(10, ct);
        }
        return threshold;
    }

    public ValueTask DisposeAsync() => _pipe.DisposeAsync();
}

public sealed partial class LocalCopyPilotTests
{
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

        await using var pipe = new StalledCopyReader(pipeName, ct);
        await pipe.ConnectAsync(process, secret);
        await pipe.SendAsync(2, Protocol.SubmitLocalCopyMethod, new { operationId, source = f.Input(name), destination = f.Output(name) });
        var marker = Path.Combine(f.Profile, "acceptance.ready");
        while (!File.Exists(marker)) await Task.Delay(10, ct);
        var sender = pipe.SendSnapshotsAsync(operationId, requests);
        var threshold = await pipe.WaitForBacklogAsync(sender);
        Assert.False(File.Exists(f.Output(name)));
        File.Delete(marker);
        var ticket = new TransferQueueStore(f.Profile).TicketPrefix(id) + ".queue";
        using (var db = new LocalDatabase(ticket, ct, readOnly: true))
        {
            while (db.Scalar("SELECT sequence FROM copy_attempt") == 1) await Task.Delay(10, ct);
            Assert.Equal(1, db.Scalar("SELECT count(*) FROM copy_attempt WHERE sequence=2 AND status='completed'"));
        }
        Assert.Equal(Hash(f.Input(name)), Hash(f.Output(name)));
        Assert.True(pipe.UnreadBytes() >= threshold);

        // Snapshot replies can complete out of order and can predate the terminal record.
        var pending = Enumerable.Range(2, requests + 1).ToHashSet();
        LocalCopyReceipt? published = null;
        while (pending.Count > 0)
        {
            var reply = await pipe.ReceiveAsync();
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
        await pipe.SendAsync(requests + 3, Protocol.GetLocalCopyReceiptMethod, new { operationId });
        var durable = await pipe.ReceiveAsync();
        Assert.Equal(requests + 3, durable.GetProperty("id").GetInt32());
        Assert.Equal(published, durable.GetProperty("result").Deserialize<LocalCopyReceipt>());
        await pipe.SendAsync(requests + 4, Protocol.ShutdownMethod, new { });
        Assert.Equal(requests + 4, (await pipe.ReceiveAsync()).GetProperty("id").GetInt32());
        await process.WaitForExitAsync(ct);
        Assert.True(process.ExitCode == 0, await stderr);
        Assert.Single((await stdout).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
            line => line == $"{operationId} after-promotion");
        Directory.Delete(f.Root, recursive: true);
    }
}
