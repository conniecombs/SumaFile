using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// Video thumbnails over IPC: <c>generate_thumbnail</c> with the position of the frame, and
/// <c>get_media_status</c>, which says who decoded them.
/// </summary>
public class VideoThumbnailIpcTests
{
    [Fact]
    public async Task AVideoThumbnailRequestCarriesItsPosition()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.GenerateVideoThumbnailAsync(@"C:\films\clip.mp4", 192, 40);
        var request = await server.ReadRequestAsync();
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeThumbnailResult(request.Id, [1, 2, 3]));
        var bytes = await call;

        Assert.Equal("generate_thumbnail", request.Method);
        var parameters = Assert.IsType<JsonElement>(request.Params);
        Assert.Equal(@"C:\films\clip.mp4", parameters.GetProperty("path").GetString());
        Assert.Equal(192u, parameters.GetProperty("size").GetUInt32());
        Assert.Equal(40, parameters.GetProperty("positionPercent").GetInt32());
        Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
    }

    /// <summary>A picture has no frame to choose, and its request stays as it was.</summary>
    [Fact]
    public async Task APictureThumbnailRequestCarriesNone()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.GenerateThumbnailAsync(@"C:\img\a.jpg", 128);
        var request = await server.ReadRequestAsync();
        await server.SendBinaryFrameAsync(BinaryFrameCodec.EncodeThumbnailResult(request.Id, [9]));
        await call;

        var parameters = Assert.IsType<JsonElement>(request.Params);
        Assert.False(parameters.TryGetProperty("positionPercent", out _));
    }

    [Fact]
    public async Task TheMediaStatusIsRead()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.GetMediaStatusAsync();
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(
            request.Id,
            new { videoHardware = 212, videoSoftware = 3, lastSoftwareReason = "no_hardware_decoder" });
        var status = await call;

        Assert.Equal("get_media_status", request.Method);
        Assert.Equal(212ul, status.VideoHardware);
        Assert.Equal(3ul, status.VideoSoftware);
        Assert.Equal("no_hardware_decoder", status.LastSoftwareReason);
    }

    [Fact]
    public async Task AStatusWithNoProcessorDecodeHasNoReason()
    {
        var (server, client) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var clientLifetime = client;

        var call = client.GetMediaStatusAsync();
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(
            request.Id,
            new { videoHardware = 5, videoSoftware = 0, lastSoftwareReason = (string?)null });
        var status = await call;

        Assert.Equal(5ul, status.VideoHardware);
        Assert.Null(status.LastSoftwareReason);
    }

    /// <summary>The app's file service passes both requests through.</summary>
    [Fact]
    public async Task TheFileServicePassesBothThrough()
    {
        var ipc = new VideoIpc();
        var service = new FileOperationService(ipc);

        var bytes = await service.GenerateVideoThumbnailAsync(@"C:\films\clip.mp4", 144, 60, CancellationToken.None);
        var status = await service.GetMediaStatusAsync(CancellationToken.None);

        Assert.Equal(new byte[] { 7 }, bytes);
        Assert.Equal((@"C:\films\clip.mp4", 144u, 60), ipc.Asked);
        Assert.Equal(2ul, status.VideoSoftware);
    }

    /// <summary>
    /// The preview pane's frame picture is asked for once the selection has rested on the video, as a
    /// picture's preview is: the file service finishes every request it is sent.
    /// </summary>
    [Fact]
    public async Task AFramePictureIsAskedForOnlyAfterTheSelectionHasRested()
    {
        var ipc = new VideoIpc();
        var service = new FileOperationService(ipc);
        var selected = System.Diagnostics.Stopwatch.GetTimestamp();

        var bytes = await service.GenerateVideoFramePictureAsync(@"C:\films\clip.mp4", 144, 25, CancellationToken.None);

        Assert.Equal(new byte[] { 7 }, bytes);
        Assert.Equal((@"C:\films\clip.mp4", 144u, 25), ipc.Asked);
        var waited = System.Diagnostics.Stopwatch.GetElapsedTime(selected, ipc.AskedAt);
        Assert.True(
            waited >= ThumbnailRouting.PreviewRequestDelay - TimeSpan.FromMilliseconds(32),
            $"The frame was asked for after {waited.TotalMilliseconds:0} ms.");
    }

    [Fact]
    public async Task AVideoTheSelectionPassedOverIsNeverAskedFor()
    {
        var ipc = new VideoIpc();
        var service = new FileOperationService(ipc);
        using var selection = new CancellationTokenSource();

        var picture = service.GenerateVideoFramePictureAsync(@"C:\films\clip.mp4", 144, 25, TimeSpan.FromSeconds(30), selection.Token);
        selection.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => picture.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(default, ipc.Asked);
    }

    /// <summary>
    /// The file service finishes every frame it is asked for; a cancel here only stops waiting for it. So a
    /// frame that was asked for is waited for, whatever the selection does next: the pane's one slot stays
    /// taken while the service works, and the selection can no longer pile several videos onto the service.
    /// </summary>
    [Fact]
    public async Task AFrameThatWasAskedForIsWaitedForAfterTheSelectionMovedOn()
    {
        var ipc = new VideoIpc { Answer = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var service = new FileOperationService(ipc);
        using var selection = new CancellationTokenSource();

        var picture = service.GenerateVideoFramePictureAsync(@"C:\films\clip.mp4", 144, 25, TimeSpan.Zero, selection.Token);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (ipc.Asked == default)
        {
            Assert.True(DateTime.UtcNow < deadline, "the frame was never asked for");
            await Task.Delay(5);
        }

        selection.Cancel();
        await Task.Delay(50);
        Assert.False(picture.IsCompleted, "the wait ended while the service still works on the frame");
        Assert.False(ipc.AskedWith.IsCancellationRequested, "the request was sent with the selection's token");

        ipc.Answer.SetResult([9]);
        Assert.Equal(new byte[] { 9 }, await picture.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private sealed class VideoIpc : NullIpc
    {
        public (string Path, uint Size, int PositionPercent) Asked { get; private set; }

        /// <summary>When set, the frame is answered when this completes.</summary>
        public TaskCompletionSource<byte[]>? Answer { get; init; }

        /// <summary>The token the latest request came with.</summary>
        public CancellationToken AskedWith { get; private set; }

        /// <summary>The <see cref="System.Diagnostics.Stopwatch"/> timestamp of the latest request.</summary>
        public long AskedAt { get; private set; }

        public override Task<byte[]> GenerateVideoThumbnailAsync(
            string path,
            uint size,
            int positionPercent,
            CancellationToken ct = default)
        {
            AskedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            AskedWith = ct;
            Asked = (path, size, positionPercent);
            return Answer is { } answer ? answer.Task.WaitAsync(ct) : Task.FromResult<byte[]>([7]);
        }

        public override Task<MediaStatus> GetMediaStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new MediaStatus { VideoSoftware = 2 });
    }
}
