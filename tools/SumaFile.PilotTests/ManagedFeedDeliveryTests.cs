using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        // Three independently signed baselines. The oldest lacks optional
        // data, the middle has stale data and the newest is content-identical.
        // Leave all three on disk so accidental reuse from a sibling is visible.
        internal async Task<FeedHandler> EnrollDirectAsync(int selected, bool priorData = true)
        {
            var middle = Directory.CreateDirectory(Path.Combine(Root, "earlier")).FullName;
            foreach (var path in Directory.GetFiles(Path.Combine(Build.Root, "trial-source")))
                File.Copy(path, Path.Combine(middle, Path.GetFileName(path)));
            File.WriteAllText(Path.Combine(middle, PilotInventory.DataFile), "earlier optional component");
            var baselines = new[]
            {
                Stage(1), StageSource(middle, 2, true), StageSource(Path.Combine(Build.Root, "trial-source"), 3, priorData),
            };
            Baseline = baselines[selected - 1];
            Candidate = baselines[^1];
            await EnrollProfilesAsync(1);
            var handler = OfferUpdate();
            handler.Offer = handler.Offer with
            {
                Version = 2, Sequence = 11, DirectBases = baselines.Select(b => b.ManifestHash()).ToArray(),
            };
            return handler;
        }
    }

    [Theory]
    [InlineData(1, false, true)]
    [InlineData(1, true, true)]
    [InlineData(2, true, false)]
    [InlineData(2, true, true)]
    [InlineData(3, false, true)]
    [InlineData(3, true, false)]
    [InlineData(3, true, true)]
    public async Task ManagedTransactionFeedDeliversDirectlyFromOnlyTheSelectedBaseline(
        int baseline, bool priorData, bool includeData)
    {
        using var setup = new ManagedSetup();
        var handler = await setup.EnrollDirectAsync(baseline, priorData);
        using var feed = handler.Open();
        await setup.LaunchAsync(setup.Profiles.Single());
        var before = setup.SelectionWithoutFeed();
        var old = JsonSerializer.Deserialize<PilotInventoryManifest>(setup.Baseline.Manifest)!;
        var installed = old.Files.Where(f => setup.Baseline.IncludeData || f.Component == "app");
        var selected = handler.Offer.Files.Where(f => includeData || f.Component == "app").ToArray();
        var changes = selected.Except(installed).ToArray();
        var report = await setup.Install.StageFeedWithReportAsync(setup.Build, feed, includeData, setup.Ct);
        var release = report.Release;
        Assert.Equal(before, setup.SelectionWithoutFeed());
        Assert.Equal("whole", report.Kind);
        Assert.Null(report.FallbackReason);
        Assert.Equal(changes.Select(f => f.Path), handler.Requested);
        Assert.Equal(changes.Sum(f => f.Length), report.PayloadBytes);
        Assert.Equal(selected.Sum(f => f.Length), report.ReusedBytes + report.PayloadBytes);
        Assert.True(report.ReusedBytes > 0);
        Assert.Equal(2 * (release.Manifest.Length + release.Signature.Length), report.MetadataBytes);
        Assert.Equal(handler.ResponseBytes, report.DownloadedBytes);
        using (var candidate = release.Verify(setup.Root, setup.Publisher, setup.Baseline.Sequence))
        {
            Assert.Equal(includeData, File.Exists(Path.Combine(candidate.Root, PilotInventory.DataFile)));
            foreach (var item in selected)
                Assert.Equal(item.Sha256, Hash(Path.Combine(candidate.Root, item.Path)).ToLowerInvariant());
        }

        handler.Requested.Clear();
        var received = handler.ResponseBytes;
        var cached = await setup.Install.StageFeedWithReportAsync(setup.Build, feed, includeData, setup.Ct);
        Assert.Equal("existing", cached.Kind);
        Assert.Equal(0, cached.PayloadBytes + cached.ReusedBytes);
        Assert.Empty(handler.Requested);
        Assert.Equal(report.MetadataBytes / 2, cached.MetadataBytes);
        Assert.Equal(handler.ResponseBytes - received, cached.DownloadedBytes);

        var consent = setup.Install.Consent(release, DateTimeOffset.UtcNow.AddMinutes(2));
        var result = await setup.Install.ActivateFeedAsync(setup.Build, feed, release, consent, setup.Ct);
        Assert.True(result.Phase == PilotPhase.Stable, result.Result);
        Assert.Equal(release.Digest, result.Selected.Digest);
        Assert.Equal(setup.Baseline.Digest, result.Predecessor?.Digest);
        // Published files must remain independent, even for zero-payload updates.
        var reused = selected.Except(changes).First();
        File.WriteAllText(Path.Combine(setup.Root, "generations", release.Digest, reused.Path), "changed");
        using var previous = setup.Baseline.Verify(setup.Root, setup.Publisher, 0);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("duplicate")]
    [InlineData("too-many")]
    [InlineData("unknown-version")]
    [InlineData("v1-with-bases")]
    [InlineData("invalid-digest")]
    public async Task ManagedTransactionFeedRejectsInvalidDirectPolicyBeforeRecordingOrFetching(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var before = setup.SelectionBytes();
        var handler = setup.OfferUpdate();
        var first = setup.Baseline.ManifestHash();
        handler.Offer = handler.Offer with
        {
            Version = fault switch { "unknown-version" => 3, "v1-with-bases" => 1, _ => 2 },
            DirectBases = fault switch
            {
                "empty" => [],
                "duplicate" => [first, first],
                "too-many" => [first, new('1', 64), new('2', 64), new('3', 64)],
                "invalid-digest" => [new('z', 64)],
                _ => [first],
            },
        };
        using var feed = handler.Open();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.StageFeedAsync(setup.Build, feed, false, setup.Ct));
        Assert.Empty(handler.Requested);
        Assert.Equal(before, setup.SelectionBytes());
    }

    [Fact]
    public async Task ManagedTransactionFeedRejectsAHoldEvenWhenAllSelectedBytesAreLocal()
    {
        using var setup = new ManagedSetup();
        var handler = await setup.EnrollDirectAsync(3);
        using var feed = handler.Open();
        var generations = setup.GenerationNames();
        var reads = 0;
        handler.OnManifest = () =>
        {
            if (++reads == 2) handler.Offer = handler.Offer with { Held = true };
        };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct));
        Assert.True(setup.Install.Read().Feed?.Held);
        Assert.Empty(handler.Requested);
        Assert.Equal(generations, setup.GenerationNames());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("missing-directory")]
    [InlineData("changed")]
    [InlineData("unlisted")]
    public async Task ManagedTransactionFeedFullFallbackCannotAuthorizeABrokenPredecessor(string fault)
    {
        using var setup = new ManagedSetup();
        var handler = await setup.EnrollDirectAsync(2);
        using var feed = handler.Open();
        await setup.LaunchAsync(setup.Profiles.Single());
        var app = Path.Combine(setup.Root, "generations", setup.Baseline.Digest, PilotInventory.Executable);
        var original = File.ReadAllBytes(app);
        var generations = Path.Combine(setup.Root, "generations");
        var saved = Path.Combine(setup.Root, "saved-generations");
        if (fault == "missing-directory") Directory.Move(generations, saved);
        if (fault == "missing") File.Delete(app);
        if (fault == "changed") File.WriteAllBytes(app, new byte[original.Length]);
        if (fault == "unlisted") handler.Offer = handler.Offer with { DirectBases = [handler.Offer.DirectBases![0]] };
        var before = setup.SelectionWithoutFeed();

        var report = await setup.Install.StageFeedWithReportAsync(setup.Build, feed, false, setup.Ct);
        Assert.Equal("full", report.Kind);
        Assert.Equal(fault == "unlisted" ? "Outside direct baseline window" : "No verified base", report.FallbackReason);
        Assert.Equal(handler.Offer.Files.Where(f => f.Component == "app").Select(f => f.Path), handler.Requested);
        Assert.Equal(0, report.ReusedBytes);
        Assert.Equal(handler.ResponseBytes, report.DownloadedBytes);
        Assert.Equal(before, setup.SelectionWithoutFeed());
        PilotConsent Consent() => setup.Install.Consent(report.Release, DateTimeOffset.UtcNow.AddMinutes(2));
        if (fault != "unlisted")
        {
            var error = Record.Exception(() => Consent());
            Assert.True(error is IOException or InvalidDataException, error?.ToString());
            Assert.Equal(before, setup.SelectionWithoutFeed());
            if (fault == "missing-directory")
                Directory.Move(Path.Combine(saved, setup.Baseline.Digest), Path.GetDirectoryName(app)!);
            else File.WriteAllBytes(app, original);
        }
        var consent = Consent();
        var result = await setup.Install.ActivateFeedAsync(setup.Build, feed, report.Release, consent, setup.Ct);
        Assert.True(result.Phase == PilotPhase.Stable, result.Result);
        Assert.Equal(report.Release.Digest, result.Selected.Digest);
    }
}
