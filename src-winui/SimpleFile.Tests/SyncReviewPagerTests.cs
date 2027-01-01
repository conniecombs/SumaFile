using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class SyncReviewPagerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheNewestRequestMayChangeThePageOrStatus(bool lateError)
    {
        var pager = new SyncReviewPager();
        var first = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        CancellationToken old = default;
        Task<bool> Load(long offset, Func<CancellationToken, Task<IReadOnlyList<int>>> read) =>
            pager.LoadAsync(offset, read, rows => events.Add($"show {rows[0]}"),
                error => events.Add(error.Message), () => events.Add("enabled"));

        var a = Load(0, token => { old = token; return first.Task; });
        var b = Load(100, _ => second.Task);
        Assert.True(old.IsCancellationRequested);
        Assert.True(pager.Busy);
        Assert.Empty(events);
        second.SetResult([2]);
        Assert.True(await b);
        Assert.False(pager.Busy);
        if (lateError) first.SetException(new IOException("late failure"));
        else first.SetResult([1]);
        Assert.False(await a);
        Assert.Equal(["show 2", "enabled"], events);
        Assert.Equal(100, pager.Offset);
        Assert.True(pager.HasPage);
        Assert.False(pager.HasNext);
    }

    [Fact]
    public async Task SavingOrAcceptingCanWaitForSupersededReadersEvenAfterTheCurrentPageIsReady()
    {
        var pager = new SyncReviewPager();
        for (var round = 0; round < 2; round++)
        {
            var slow = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
            var old = pager.LoadAsync(0, _ => slow.Task, _ => { }, error => throw error, () => { });
            Assert.True(await pager.LoadAsync(100, _ => Task.FromResult<IReadOnlyList<int>>([1]),
                _ => { }, error => throw error, () => { }));
            Assert.True(pager.HasPage);
            Assert.False(pager.Busy);

            var ready = pager.ReadersFinished;
            Assert.False(ready.IsCompleted);
            using var work = new CancellationTokenSource();
            var stopped = ready.WaitAsync(work.Token);
            work.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped);
            Assert.False(ready.IsCompleted);
            slow.SetResult([0]);
            Assert.False(await old);
            await ready.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(pager.ReadersFinished.IsCompletedSuccessfully);
        }
    }

    private sealed class Lease : IDisposable
    {
        internal int Disposals { get; private set; }
        public void Dispose() => Disposals++;
    }

    [Fact]
    public async Task ClosingCancelsReadersAndReleasesThePlanAfterTheLastReaderExits()
    {
        var pager = new SyncReviewPager();
        var lease = new Lease();
        var older = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newer = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken current = default;
        var changes = 0;
        Task<bool> Open(Task<IReadOnlyList<int>> result) => pager.LoadAsync(0,
            token => { current = token; return result; }, _ => changes++, _ => changes++, () => changes++);
        var a = Open(older.Task);
        var b = Open(newer.Task);
        pager.Close(lease);
        pager.Close(null);
        Assert.True(current.IsCancellationRequested);
        newer.SetException(new IOException("unplugged"));
        Assert.False(await b);
        Assert.Equal(0, lease.Disposals);
        older.SetResult([1]);
        Assert.False(await a);
        Assert.Equal(1, lease.Disposals);
        Assert.False(await Open(Task.FromResult<IReadOnlyList<int>>([3])));
        Assert.Equal(0, changes);
        Assert.Throws<ObjectDisposedException>(() => current.WaitHandle);
    }

    [Fact]
    public async Task StoppingDialogWorkCancelsItsReadAndReleasesControlsWithoutPublishing()
    {
        using var work = new CancellationTokenSource();
        var pager = new SyncReviewPager();
        var result = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken read = default;
        var events = new List<string>();
        var pending = pager.LoadAsync(0, token => { read = token; return result.Task; },
            _ => events.Add("page"), _ => events.Add("failure"), () => events.Add("finish"), work.Token);
        work.Cancel();
        Assert.True(read.IsCancellationRequested);
        result.SetResult([1]);
        Assert.False(await pending);
        Assert.Equal(["finish"], events);
        Assert.False(pager.Busy);
        Assert.False(pager.HasPage);
    }

    [Fact]
    public async Task AFailedReadReleasesTheControlsButCannotAuthorizeRun()
    {
        var pager = new SyncReviewPager();
        var errors = new List<string>();
        var enabled = 0;
        Task<bool> Open(Task<IReadOnlyList<int>> result) => pager.LoadAsync(0, _ => result,
            _ => { }, error => errors.Add(error.Message), () => enabled++);
        Assert.True(await Open(Task.FromResult<IReadOnlyList<int>>([1])));
        Assert.False(await Open(Task.FromException<IReadOnlyList<int>>(new IOException("offline"))));
        Assert.Equal(["offline"], errors);
        Assert.False(pager.Busy);
        Assert.False(pager.HasPage);
        Assert.True(await Open(Task.FromResult<IReadOnlyList<int>>([])));
        Assert.True(pager.HasPage);
        Assert.Equal(3, enabled);
    }

    [Fact]
    public async Task FailureOnTheNextPageAllowsRetryOrReturnToThePreviousPage()
    {
        var pager = new SyncReviewPager();
        Assert.True(await pager.LoadAsync(0, _ => Task.FromResult<IReadOnlyList<int>>([1]),
            _ => { }, error => throw error, () => { }));
        Assert.False(await pager.LoadAsync<int>(100, _ => throw new IOException("drive busy"),
            _ => { }, _ => { }, () => { }));
        Assert.False(pager.HasPage);
        Assert.Equal(2, pager.Number);
        Assert.Equal(0, pager.Offset - SyncReviewPager.PageSize);
        Assert.True(pager.TryJump("2", 201, out var retry));
        Assert.Equal(100, retry);
        Assert.True(pager.TryJump("1", 201, out var previous));
        Assert.Equal(0, previous);
    }

    [Fact]
    public async Task EnterTwiceLoadsOnePageAndHonorsBoundsIncludingTheLastShortPage()
    {
        var pager = new SyncReviewPager();
        var read = new TaskCompletionSource<IReadOnlyList<int>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = -1;
        var loads = 0;
        Task<bool> Enter(string number) => pager.TryJump(number, 201, out var offset)
            ? pager.LoadAsync(offset, _ => { loads++; return read.Task; }, rows => selected = rows[0], error => throw error, () => { })
            : Task.FromResult(false);
        foreach (var invalid in new[] { "", "-1", "0", "4", "9223372036854775807", "2.5" })
            Assert.False(await Enter(invalid));
        var first = Enter("3");
        Assert.False(await Enter("3"));
        read.SetResult([201]);
        Assert.True(await first);
        Assert.False(await Enter("3"));
        Assert.Equal(1, loads);
        Assert.Equal(201, selected);
        Assert.Equal(200, pager.Offset);
        Assert.False(pager.HasNext);
        Assert.True(pager.TryJump("1", 201, out var start));
        Assert.Equal(0, start);
        Assert.Equal(92233720368547759L, SyncReviewPager.Pages(long.MaxValue));
        Assert.Equal(0, SyncReviewPager.Pages(0));
        Assert.Equal(2, SyncReviewPager.Pages(200));
    }

    [Fact]
    public async Task OnlyTheLookaheadDeterminesWhetherAnotherFilteredPageExists()
    {
        var pager = new SyncReviewPager();
        var counts = new List<int>();
        foreach (var count in new[] { 101, 100, 0 })
        {
            await pager.LoadAsync(0, _ => Task.FromResult<IReadOnlyList<int>>(Enumerable.Range(0, count).ToArray()),
                rows => counts.Add(rows.Count), error => throw error, () => { });
            Assert.Equal(count > 100, pager.HasNext);
        }
        Assert.Equal([100, 100, 0], counts);
    }
}
