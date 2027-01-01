using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        internal async Task<FeedHandler> EnrollBundlesAsync(int from = 4, bool unchanged = false,
            bool includeData = true, bool directWindow = true, (int Basis, int Target)? largePair = null)
        {
            PreparePackages(from, unchanged, includeData, directWindow, largePair);
            await EnrollProfilesAsync(1);
            var handler = new FeedHandler(Source(5), _key,
                JsonSerializer.Deserialize<PilotInventoryManifest>(Candidate.Manifest)!);
            var index = "/v1/bundles/" + Candidate.Digest;
            handler.BundleResponse = path =>
            {
                if (path == index + ".json") return Bundles.Manifest;
                if (path == index + ".sig") return Bundles.Signature;
                var plan = Plans.Plans.First(p => path == "/v1/objects/" + p.Sha256);
                handler.Requested.Add(plan.Sha256);
                return File.ReadAllBytes(Path.Combine(Packages, plan.Sha256 + ".bin"));
            };
            return handler;
        }

        internal Task<PilotFeedStage> FetchPackagesAsync(PilotFeedTransport feed, Func<bool>? busy = null) =>
            Install.StageBundleFeedAsync(Build, feed, Candidate.IncludeData, Ct, busy);
    }

    [DeltaTheory]
    [InlineData(1, "full")]
    [InlineData(2, "delta")]
    [InlineData(3, "delta")]
    [InlineData(4, "delta")]
    public async Task ManagedTransactionDeltaFeedMatchesFull(int from, string kind)
    {
        using var setup = new ManagedSetup();
        var handler = await setup.EnrollBundlesAsync(from);
        using var feed = handler.Open();
        var before = setup.SelectionWithoutFeed();
        var stage = await setup.FetchPackagesAsync(feed, () => true);
        var choice = setup.Plans.Plans.Single(p => p.Kind == kind &&
            (p.Base is null || p.Base == setup.Baseline.Digest));
        Assert.Equal(kind, stage.Kind);
        Assert.Equal(choice.Sha256, Assert.Single(handler.Requested));
        Assert.Equal(choice.Length, stage.PayloadBytes);
        Assert.Equal(handler.ResponseBytes, stage.DownloadedBytes);
        Assert.Equal(stage.DownloadedBytes, stage.Delivery!.EstimatedBytes);
        Assert.Equal(stage.DownloadedBytes, stage.Delivery.RequestedBytes);
        Assert.True(stage.Delivery.PacedChunks > 0);
        using (var inventory = stage.Release.Verify(setup.Root, setup.Publisher, from)) setup.AssertTarget(inventory);

        handler.Requested.Clear();
        var cached = await setup.FetchPackagesAsync(feed);
        Assert.Equal("existing", cached.Kind);
        Assert.Empty(handler.Requested);
        Assert.Equal(stage.DownloadedBytes + cached.DownloadedBytes, handler.ResponseBytes);

        // Force an independent, ordinary full feed download of this exact
        // signed release. Keep the original output for byte-for-byte comparison.
        var generations = Path.Combine(setup.Root, "generations");
        var first = Path.Combine(setup.Root, "assembled");
        Directory.Move(Path.Combine(generations, stage.Release.Digest), first);
        handler.BundleResponse = null;
        var direct = await setup.Install.StageFeedWithReportAsync(setup.Build, feed, true, setup.Ct);
        Assert.Equal(from == 1 ? "full" : "whole", direct.Kind);
        Assert.Equal(stage.Release.Digest, direct.Release.Digest);
        using (var inventory = direct.Release.Verify(setup.Root, setup.Publisher, from)) setup.AssertTarget(inventory);
        Directory.Move(Path.Combine(generations, direct.Release.Digest), Path.Combine(setup.Root, "direct"));
        Directory.Move(Path.Combine(generations, setup.Baseline.Digest), Path.Combine(setup.Root, "baseline"));
        var full = await setup.Install.StageFeedWithReportAsync(setup.Build, feed, true, setup.Ct);
        Assert.Equal("full", full.Kind);
        Assert.Equal(stage.Release.Digest, full.Release.Digest);
        Assert.Equal(stage.DownloadedBytes + cached.DownloadedBytes + direct.DownloadedBytes + full.DownloadedBytes,
            handler.ResponseBytes);
        if (kind == "delta") Assert.True(stage.DownloadedBytes * 100 <= direct.DownloadedBytes * 95);
        using var verified = full.Release.Verify(setup.Root, setup.Publisher, from);
        setup.AssertTarget(verified);
        foreach (var file in Directory.GetFiles(verified.Root))
            Assert.Equal(File.ReadAllBytes(file), File.ReadAllBytes(Path.Combine(first, Path.GetFileName(file))));
        Assert.Equal(before, setup.SelectionWithoutFeed());
        FileRevision.PublishPilotRecord(Path.Combine(setup.Build.Root, $"bundle-feed-{from}.json"),
            JsonSerializer.SerializeToUtf8Bytes(new
            {
                version = 1, baseline = from, basis = setup.Baseline.Digest, target = stage.Release.Digest,
                kind, body = stage.PayloadBytes, metadata = stage.MetadataBytes, total = stage.DownloadedBytes,
                direct = direct.DownloadedBytes, full = full.DownloadedBytes, reused = direct.ReusedBytes,
                cache = cached.DownloadedBytes,
            }));
    }

    [DeltaTheory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task ManagedTransactionDeltaFeedRequiresExplicitBaseAndSelectedComponent(bool data, bool listed)
    {
        using var setup = new ManagedSetup();
        var handler = await setup.EnrollBundlesAsync(unchanged: true, includeData: data, directWindow: listed);
        using var feed = handler.Open();
        var report = await setup.FetchPackagesAsync(feed);
        Assert.Equal(listed ? "whole" : "full", report.Kind);
        Assert.Equal(listed, report.PayloadBytes == 0);
        Assert.Equal(listed, handler.Requested.Count == 0);
        Assert.Equal(handler.ResponseBytes, report.DownloadedBytes);
        using var verified = report.Release.Verify(setup.Root, setup.Publisher, 4);
        setup.AssertTarget(verified);
    }

    [DeltaTheory]
    [InlineData(1, "whole")]
    [InlineData(2, "full")]
    [InlineData(3, null)]
    public async Task ManagedTransactionDeltaFeedRetriesOnlyDamagedBodies(int bad, string? kind)
    {
        using var setup = new ManagedSetup();
        var handler = await setup.EnrollBundlesAsync();
        var serve = handler.BundleResponse!;
        handler.BundleResponse = path =>
        {
            var bytes = serve(path);
            if (handler.Requested.Count > 0 && handler.Requested.Count <= bad) bytes[0] ^= 1;
            return bytes;
        };
        using var feed = handler.Open();
        var before = setup.GenerationNames();
        if (kind is null)
        {
            await Assert.ThrowsAnyAsync<IOException>(() => setup.FetchPackagesAsync(feed));
            Assert.Equal(before, setup.GenerationNames());
        }
        else
        {
            var stage = await setup.FetchPackagesAsync(feed);
            Assert.Equal(kind, stage.Kind);
            Assert.Equal(bad + 1, stage.Delivery!.Attempts);
            Assert.Equal(handler.ResponseBytes, stage.DownloadedBytes);
            Assert.Equal(stage.DownloadedBytes, stage.Delivery.RequestedBytes);
            Assert.True(stage.DownloadedBytes > stage.Delivery.EstimatedBytes);
            using var verified = stage.Release.Verify(setup.Root, setup.Publisher, 4);
            setup.AssertTarget(verified);
        }
        var expected = new[] { "delta", "whole", "full" }.Take(bad + 1).Select(kind =>
            setup.Plans.Plans.Single(p => p.Kind == kind && (p.Base is null || p.Base == setup.Baseline.Digest)).Sha256);
        Assert.Equal(expected, handler.Requested);
    }

    [DeltaTheory]
    [InlineData("signature")]
    [InlineData("target")]
    [InlineData("change-set")]
    [InlineData("withdraw")]
    [InlineData("cancel")]
    public async Task ManagedTransactionDeltaFeedRejectsInvalidOrWithdrawnOffers(string fault)
    {
        using var setup = new ManagedSetup();
        var handler = await setup.EnrollBundlesAsync();
        var plans = setup.Plans;
        switch (fault)
        {
            case "signature": setup.Bundles.Signature[0] ^= 1; break;
            case "target": setup.Resign(plans with { Target = setup.Baseline.Digest }); break;
            case "change-set":
                var delta = plans.Plans.Single(p => p.Kind == "delta" && p.Base == setup.Baseline.Digest);
                delta.Entries[0] = delta.Entries[0] with { Path = PilotInventory.Executable };
                setup.Resign(plans);
                break;
            case "withdraw":
                handler.OnManifest = () =>
                {
                    if (handler.Requested.Count > 0) handler.Offer = handler.Offer with { Held = true };
                };
                break;
        }
        using var feed = handler.Open();
        var before = setup.SelectionWithoutFeed();
        var names = setup.GenerationNames();
        if (fault == "cancel")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                setup.FetchPackagesAsync(feed, () => { setup.Deadline.Cancel(); return true; }));
        else
            await Assert.ThrowsAsync<InvalidDataException>(() => setup.FetchPackagesAsync(feed));
        Assert.Equal(fault is "withdraw" or "cancel" ? 1 : 0, handler.Requested.Count);
        Assert.Equal(fault == "withdraw", setup.Install.Read().Feed!.Held);
        Assert.Equal(before, setup.SelectionWithoutFeed());
        Assert.Equal(names, setup.GenerationNames());
    }
}
