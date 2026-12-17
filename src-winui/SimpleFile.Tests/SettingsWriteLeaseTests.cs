using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class SettingsWriteLeaseTests
{
    [Fact]
    public async Task ConcurrentWritersCanHandOffWithoutDeletePendingOrLostUpdates()
    {
        var key = $"test-{Guid.NewGuid():N}";
        var file = Path.Combine(SumaFilePaths.DataDirectory, "locks", key + ".lock");
        try
        {
            using (var first = await SettingsWriteLease.AcquireAsync(key, default))
            {
                using var cancel = new CancellationTokenSource();
                var waiting = SettingsWriteLease.AcquireAsync(key, cancel.Token);
                cancel.CancelAfter(90);
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
            }
            Assert.True(File.Exists(file));
            var updates = 0;
            await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
            {
                for (var round = 0; round < 24; round++)
                {
                    using var held = await SettingsWriteLease.AcquireAsync(key, default);
                    var before = updates;
                    await Task.Yield();
                    updates = before + 1;
                }
            }));
            Assert.Equal(288, updates);
            Assert.Equal(0, new FileInfo(file).Length);
        }
        finally { File.Delete(file); }
    }
}
