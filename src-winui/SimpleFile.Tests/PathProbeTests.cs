using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class PathProbeTests
{
    [Fact]
    public async Task TimedOutProviderKeepsItsTwoSlotsButOtherVolumesStillWork()
    {
        var probes = new PathProbe();
        using var release = new ManualResetEventSlim();
        var count = 0;
        int Stuck()
        {
            Interlocked.Increment(ref count);
            release.Wait(TimeSpan.FromSeconds(5));
            return 8;
        }
        try
        {
            var first = probes.ReadAsync(@"S:\a", Stuck, TimeSpan.FromMilliseconds(450));
            var second = probes.ReadAsync(@"s:\b", Stuck, TimeSpan.FromMilliseconds(450));
            Assert.Equal(42, await probes.ReadAsync(@"D:\fast", () => 42, TimeSpan.FromSeconds(1)));
            await Assert.ThrowsAsync<TimeoutException>(() => first);
            await Assert.ThrowsAsync<TimeoutException>(() => second);
            await Assert.ThrowsAsync<TimeoutException>(() => probes.ReadAsync(@"S:\c", Stuck, TimeSpan.FromMilliseconds(50)));
            Assert.Equal(2, Volatile.Read(ref count));
        }
        finally { release.Set(); }
        Assert.Equal(5, await probes.ReadAsync(@"S:\fast", () => 5, TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task CancellationAndFailureDoNotPoisonTheNextQuery()
    {
        var probes = new PathProbe();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var path = @"\\server\volume";
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probes.ReadAsync(path, () => 1, TimeSpan.FromSeconds(1), cancellation.Token));
        await Assert.ThrowsAsync<IOException>(() => probes.ReadAsync<int>(path, () => throw new IOException(), TimeSpan.FromSeconds(1)));
        Assert.True(await probes.ReadAsync(path, () => true, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task EquivalentShareSpellingsShareTwoWorkersAndLeaveOtherSharesAvailable()
    {
        var probes = new PathProbe();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        Task<int> Slow(CancellationToken _)
        {
            if (Interlocked.Increment(ref entered) == 2) started.TrySetResult();
            return hold.Task;
        }
        var first = probes.RunAsync(@"\\nas\photos\a", Slow, TimeSpan.FromSeconds(10));
        var second = probes.RunAsync(@"\\?\UNC\NAS\Photos\b", Slow, TimeSpan.FromSeconds(10));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, probes.ActiveShares);
            await Assert.ThrowsAsync<TimeoutException>(() => probes.RunAsync("//nas/photos/c", Slow, TimeSpan.FromMilliseconds(80)));
            Assert.Equal(2, Volatile.Read(ref entered));
            for (var i = 0; i < 32; i++)
                Assert.Equal(i, await probes.ReadAsync($@"\\nas\projects{i}", () => i, TimeSpan.FromSeconds(1)));
            Assert.Equal(1, probes.ActiveShares);
        }
        finally { hold.TrySetResult(42); }
        Assert.Equal(42, await first);
        Assert.Equal(42, await second);
        Assert.Equal(0, probes.ActiveShares);
    }

    [Fact]
    public async Task CancellingTheSharedWaitReleasesBothReservations()
    {
        var probes = new PathProbe();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var active = Enumerable.Range(0, 16).Select(i => probes.RunAsync($@"\\nas\busy{i}", _ =>
        {
            if (Interlocked.Increment(ref entered) == 16) started.TrySetResult();
            return hold.Task;
        }, TimeSpan.FromSeconds(10))).ToArray();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            using var stop = new CancellationTokenSource();
            var extra = probes.ReadAsync(@"\\nas\extra", () => 1, TimeSpan.FromSeconds(5), stop.Token);
            Assert.Equal(17, probes.ActiveShares);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extra);
            Assert.Equal(16, probes.ActiveShares);
            Assert.Equal(42, await probes.ReadAsync(@"\\?\D:\project", () => 42, TimeSpan.FromSeconds(1)));
        }
        finally { hold.TrySetResult(1); }
        await Task.WhenAll(active);
        Assert.Equal(0, probes.ActiveShares);
    }
}
