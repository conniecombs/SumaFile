using System.Diagnostics;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Compare real response bodies for the same signed target and selection.
    // These are private fixtures with no live engines or external endpoints.
    [Fact]
    public async Task ManagedTransactionFeedMeasuresEachDirectUpdateAgainstItsOwnFullDownload()
    {
        var samples = new List<object>();
        string? stage = null;
        foreach (var baseline in new[] { 1, 2, 3 })
        foreach (var includeData in new[] { false, true })
        {
            using var setup = new ManagedSetup();
            stage = setup.Build.Root;
            var handler = await setup.EnrollDirectAsync(baseline);
            using var feed = handler.Open();
            var files = handler.Offer.Files.Where(f => includeData || f.Component == "app").ToArray();
            var selected = files.Sum(f => f.Length);
            var before = setup.SelectionWithoutFeed();
            var watch = Stopwatch.StartNew();
            var direct = await setup.Install.StageFeedWithReportAsync(setup.Build, feed, includeData, setup.Ct);
            var directMs = watch.Elapsed.TotalMilliseconds;
            var received = handler.ResponseBytes;
            Assert.Equal("whole", direct.Kind);
            Assert.Equal(received, direct.DownloadedBytes);
            Assert.Equal(selected, direct.ReusedBytes + direct.PayloadBytes);

            // Remove both the cache hit and the base from consideration by
            // retaining them under separate names inside this fresh fixture.
            var generations = Path.Combine(setup.Root, "generations");
            Directory.Move(Path.Combine(generations, direct.Release.Digest), Path.Combine(setup.Root, "direct"));
            Directory.Move(Path.Combine(generations, setup.Baseline.Digest), Path.Combine(setup.Root, "base"));
            watch.Restart();
            var full = await setup.Install.StageFeedWithReportAsync(setup.Build, feed, includeData, setup.Ct);
            var fullMs = watch.Elapsed.TotalMilliseconds;
            Assert.Equal("full", full.Kind);
            Assert.Equal(full.DownloadedBytes, handler.ResponseBytes - received);
            Assert.Equal(direct.Release.Digest, full.Release.Digest);
            Assert.Equal(direct.MetadataBytes, full.MetadataBytes);
            Assert.Equal(selected, full.PayloadBytes);
            Assert.Equal(direct.ReusedBytes, full.DownloadedBytes - received);
            Assert.Equal(before, setup.SelectionWithoutFeed());
            samples.Add(new
            {
                baseline, includeData, target = direct.Release.Digest, selected,
                metadata = direct.MetadataBytes, reused = direct.ReusedBytes,
                directBytes = received, fullBytes = full.DownloadedBytes, directMs, fullMs,
            });
        }

        // Only the evidence runner collects files from the staged build.
        if (Environment.GetEnvironmentVariable("SUMAFILE_DELTA_PILOT") == "1")
            FileRevision.PublishPilotRecord(Path.Combine(stage!, "feed-measurements.json"),
                JsonSerializer.SerializeToUtf8Bytes(new { version = 1, unit = "fixture response body bytes", samples }));
    }
}
