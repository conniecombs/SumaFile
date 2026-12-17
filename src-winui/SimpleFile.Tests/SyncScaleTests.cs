using System.Diagnostics;
using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

// GC.GetTotalMemory measures the entire process. Exclude unrelated test
// allocations from the measurement without relaxing the retained-byte limit.
[CollectionDefinition("Sync memory measurements", DisableParallelization = true)]
public sealed class SyncMemoryMeasurements { }

[Collection("Sync memory measurements")]
public class SyncScaleTests
{
    [Fact]
    public async Task InventoryKeepsTheLastPageQueryableWithBoundedManagedMemory()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_SYNC_SCALE_FIXTURE");
        var generated = string.IsNullOrEmpty(root);
        if (generated)
        {
            root = Directory.CreateTempSubdirectory("sync-scale-").FullName;
            var left = Directory.CreateDirectory(Path.Combine(root!, "left"));
            var right = Directory.CreateDirectory(Path.Combine(root!, "right"));
            for (var i = 0; i < 1000; i++) File.WriteAllText(Path.Combine(left.FullName, $"photo-{i:D7}.jpg"), "");
            File.WriteAllText(Path.Combine(right.FullName, "anchor.txt"), "untouched");
        }
        else Assert.True(File.Exists(Path.Combine(root!, ".sumafile-test-inventory")));
        try
        {
            var pair = new SyncPair
            {
                Left = Path.Combine(root!, "left"), Right = Path.Combine(root!, "right"), Name = "Albums", Mode = SyncMode.MirrorToRight,
            };
            var timer = Stopwatch.StartNew();
            var before = GC.GetTotalMemory(true);
            using var plan = await SyncPlan.PreviewAsync(pair, profile: root);
            var scanMs = timer.Elapsed.TotalMilliseconds;
            var managedDelta = GC.GetTotalMemory(true) - before;
            Assert.Equal(generated ? 1000 : 2_000_300, plan.Summary.ToRight);
            Assert.Equal(1, plan.Summary.DeleteRight);
            timer.Restart();
            var page = await plan.PageAsync(SyncGroup.ToRight, offset: plan.Summary.ToRight - 10);
            var lastPageMs = timer.Elapsed.TotalMilliseconds;
            Assert.Equal(10, page.Count);
            timer.Restart();
            var match = await plan.PageAsync(filter: generated ? "photo-0000999" : "photo-1999999");
            var filterMs = timer.Elapsed.TotalMilliseconds;
            Assert.Single(match);
            Assert.True(managedDelta < 96 * 1024 * 1024, $"Retained {managedDelta:N0} managed bytes");
            if (!generated) File.WriteAllText(Path.Combine(root!, "sync-metrics.json"),
                JsonSerializer.Serialize(new { plan.Summary, scanMs, managedDelta, lastPageMs, filterMs }));
        }
        finally { if (generated) Directory.Delete(root!, true); }
    }

    [Fact]
    public void PersistentFilenameSearchReportsCostAndFindsDistantMatches()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_SYNC_SCALE_FIXTURE");
        var generated = string.IsNullOrEmpty(root);
        if (generated)
        {
            root = Directory.CreateTempSubdirectory("names-scale-").FullName;
            var left = Directory.CreateDirectory(Path.Combine(root, "left")).FullName;
            for (var i = 0; i < 1000; i++) File.WriteAllText(Path.Combine(left, $"photo-{i:D7}.jpg"), "");
        }
        else Assert.True(File.Exists(Path.Combine(root!, ".sumafile-test-inventory")));
        try
        {
            var folder = Path.Combine(root!, "left");
            var db = Path.Combine(root!, "index", "catalog.db");
            var catalog = new FileNameCatalog(db);
            var diskBefore = catalog.DiskBytes;
            using var process = Process.GetCurrentProcess();
            var before = GC.GetTotalMemory(true);
            var memory = process.WorkingSet64;
            var timer = Stopwatch.StartNew();
            var indexed = catalog.Refresh(folder);
            var scanMs = timer.Elapsed.TotalMilliseconds;
            var managedDelta = GC.GetTotalMemory(true) - before;
            process.Refresh();
            var peak = process.PeakWorkingSet64;
            Assert.Equal(generated ? 1000L : 2_000_300L, indexed.Entries);
            var needle = generated ? "photo-0000999" : "photo-1999999";
            var reopened = new FileNameCatalog(db);
            var samples = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                reopened.SetCacheLimit(8 * SessionCachePolicy.MiB, clear: true);
                timer.Restart();
                var hit = reopened.Find(needle);
                samples.Add(timer.Elapsed.TotalMilliseconds);
                Assert.Equal(needle + ".jpg", Assert.Single(hit.Items).Name);
            }
            var cachedMs = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                timer.Restart();
                var hit = reopened.Find(needle);
                cachedMs.Add(timer.Elapsed.TotalMilliseconds);
                Assert.Equal(needle + ".jpg", Assert.Single(hit.Items).Name);
            }
            Assert.Equal(5, reopened.CacheStats.Hits);
            timer.Restart();
            var common = reopened.Find("photo");
            var commonMs = timer.Elapsed.TotalMilliseconds;
            Assert.True(common.Limited);
            Assert.Equal(250, common.Items.Count);
            Assert.True(managedDelta < 96 * 1024 * 1024, $"Retained {managedDelta:N0} managed bytes");
            if (!generated) File.WriteAllText(Path.Combine(root!, "catalog-metrics.json"),
                JsonSerializer.Serialize(new { indexed.Entries, scanMs, samples, cachedMs, commonMs, managedDelta, memory, peak, diskBefore, catalog.DiskBytes }));
        }
        finally { if (generated) Directory.Delete(root!, true); }
    }

    private sealed class NoCopiesExpected : ISyncTransport
    {
        public Task<IReadOnlyList<TransferResult>> CopyAsync(TransferItemRequest[] files, string root, SyncControl control,
            IProgress<ProgressUpdate>? progress, CancellationToken token) => throw new InvalidOperationException("Unexpected copy.");
        public Task<string?> RecycleAsync(string path) => throw new InvalidOperationException("Unexpected deletion.");
    }

    [Fact]
    public async Task DifferentTimesOnTwoMillionMatchingImagesNeedNoTransfersOrRepeatReview()
    {
        var root = Environment.GetEnvironmentVariable("SUMAFILE_SYNC_MIRROR_FIXTURE");
        var generated = string.IsNullOrEmpty(root);
        if (generated)
        {
            root = Directory.CreateTempSubdirectory("time-scale-").FullName;
            var left = Directory.CreateDirectory(Path.Combine(root, "left")).FullName;
            var right = Directory.CreateDirectory(Path.Combine(root, "mirror")).FullName;
            for (var i = 0; i < 1000; i++)
            {
                var name = $"photo-{i:D7}.jpg";
                File.WriteAllText(Path.Combine(left, name), "photo");
                File.SetLastWriteTimeUtc(Path.Combine(left, name), new DateTime(2010, 4, 12, 12, 0, 0, DateTimeKind.Utc));
                File.WriteAllText(Path.Combine(right, name), "photo");
            }
        }
        else Assert.True(File.Exists(Path.Combine(root!, ".sumafile-test-inventory")));
        try
        {
            var pair = new SyncPair
            {
                Left = Path.Combine(root!, "left"), Right = Path.Combine(root!, "mirror"), Name = "Albums", Mode = SyncMode.TwoWay,
            };
            var count = generated ? 1000 : 2_000_000;
            var folders = generated ? 0 : 300;
            using var process = Process.GetCurrentProcess();
            var before = GC.GetTotalMemory(true);
            var memory = process.WorkingSet64;
            var timer = Stopwatch.StartNew();
            using var initial = await SyncPlan.PreviewAsync(pair, profile: root);
            var scanMs = timer.Elapsed.TotalMilliseconds;
            var first = initial.Summary;
            Assert.Equal(count, first.SameSize);
            Assert.Equal(folders, first.Unchanged);
            Assert.Equal(0, first.Actions + first.Conflicts + first.Blocked);
            timer.Restart();
            var tail = await initial.PageAsync(SyncGroup.OtherTime, offset: count - 10);
            var lastPageMs = timer.Elapsed.TotalMilliseconds;
            Assert.Equal(10, tail.Count);
            timer.Restart();
            var report = await initial.ExecuteAsync(new NoCopiesExpected(), new(), new());
            var rememberMs = timer.Elapsed.TotalMilliseconds;
            Assert.Equal(0, report.Completed + report.Failed + report.Skipped);
            initial.Dispose();
            timer.Restart();
            using var second = await SyncPlan.PreviewAsync(pair, profile: root);
            var secondMs = timer.Elapsed.TotalMilliseconds;
            Assert.True(second.HasHistory);
            Assert.Equal(count + folders, second.Summary.Unchanged);
            Assert.Equal(0, second.Summary.Changes);
            var managedDelta = GC.GetTotalMemory(true) - before;
            process.Refresh();
            var peak = process.PeakWorkingSet64;
            Assert.True(managedDelta < 96 * 1024 * 1024, $"Retained {managedDelta:N0} managed bytes");
            if (!generated) File.WriteAllText(Path.Combine(root!, "sync-mirror-metrics.json"),
                JsonSerializer.Serialize(new { first, scanMs, lastPageMs, rememberMs, second = second.Summary, secondMs, managedDelta, memory, peak }));
        }
        finally { if (generated) Directory.Delete(root!, true); }
    }
}
