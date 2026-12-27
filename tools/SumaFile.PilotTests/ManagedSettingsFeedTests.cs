using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        internal string SettingsSource => Path.Combine(PilotPreparation.Parent(Root), PilotPreparation.DirectoryName);

        internal PilotSettingsSession SettingsFeed()
        {
            Assert.False(Directory.Exists(SettingsSource));
            Directory.CreateDirectory(SettingsSource);
            File.WriteAllBytes(Path.Combine(SettingsSource, PilotPreparation.Lease), []);
            File.WriteAllBytes(Path.Combine(SettingsSource, "manifest.json"), Candidate.Manifest);
            File.WriteAllBytes(Path.Combine(SettingsSource, "manifest.sig"), Candidate.Signature);
            File.WriteAllBytes(Path.Combine(SettingsSource, Candidate.Digest + ".json"), Bundles.Manifest);
            File.WriteAllBytes(Path.Combine(SettingsSource, Candidate.Digest + ".sig"), Bundles.Signature);
            foreach (var body in Plans.Plans.Where(p => p.Length > 0).Select(p => p.Sha256 + ".bin").Distinct())
                File.Copy(Path.Combine(Packages, body), Path.Combine(SettingsSource, body));
            return new(Build.Root, Root);
        }

        internal void WithdrawOffer()
        {
            var offer = JsonSerializer.Deserialize<PilotInventoryManifest>(Candidate.Manifest)! with { Held = true };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(offer);
            File.WriteAllBytes(Path.Combine(SettingsSource, "manifest.json"), bytes);
            File.WriteAllBytes(Path.Combine(SettingsSource, "manifest.sig"), _key.SignData(bytes, HashAlgorithmName.SHA256));
        }
    }

    [DeltaTheory]
    [InlineData(1, "full")]
    [InlineData(2, "delta")]
    [InlineData(4, "delta")]
    [InlineData(4, "delta", true)]
    public async Task ManagedTransactionSettingsPreparesSignedBundlesBeforeRequestingApproval(int from, string expected,
        bool segmented = false)
    {
        using var setup = new ManagedSetup();
        _ = await setup.EnrollBundlesAsync(from, largePair: segmented ? (9 << 20, (9 << 20) + 17) : null);
        if (segmented) Assert.Equal(PilotInventory.BundleV2, setup.Plans.Format);
        await setup.LaunchAsync(setup.Profiles.Single());
        var session = setup.SettingsFeed();
        Assert.True(session.Read().CanPrepare);
        Assert.False(session.Read().CanReview);
        Assert.Throws<InvalidOperationException>(session.Review);
        var before = setup.SelectionWithoutFeed();
        var staged = await session.PrepareAsync(setup.Job);
        Assert.Equal(expected, staged.Delivery);
        Assert.Equal(setup.Candidate.Digest, staged.Release.Digest);
        Assert.Equal(before, setup.SelectionWithoutFeed());
        Assert.True(staged.DownloadedBytes > 0);
        using (var generation = staged.Release.Verify(setup.Root, setup.Publisher, from)) setup.AssertTarget(generation);
        var reopened = new PilotSettingsSession(setup.Build.Root, setup.Root);
        var cached = await reopened.PrepareAsync(setup.Job);
        Assert.Equal("existing", cached.Delivery);
        Assert.True(cached.DownloadedBytes < staged.DownloadedBytes);
        Assert.Equal(before, setup.SelectionWithoutFeed());
        Assert.True(reopened.Read().CanReview);
        var consent = reopened.Review();
        Assert.Equal(setup.Install.Read().Feed, consent.Feed);
        Assert.Equal(from, reopened.Read().Selected);
        var result = await reopened.ExecuteAsync(consent, setup.Job);
        Assert.True(result.Phase == PilotPhase.Stable, result.Detail);
        Assert.Equal(5, result.Selected);
        Assert.False(result.CanReview);
        Assert.False(consent.IsCurrent(result, DateTimeOffset.UtcNow));
        Assert.Equal(setup.Baseline.Digest, setup.Install.Read().Predecessor?.Digest);
    }

    [DeltaTheory]
    [InlineData("occupied")]
    [InlineData("damaged")]
    [InlineData("stale")]
    public async Task ManagedTransactionSettingsRejectsUnownedOrStalePreparation(string fault)
    {
        using var setup = new ManagedSetup();
        _ = await setup.EnrollBundlesAsync(from: 2);
        await setup.LaunchAsync(setup.Profiles.Single());
        var session = setup.SettingsFeed();
        var before = setup.SelectionWithoutFeed();
        var saved = Path.Combine(PilotPreparation.Parent(setup.Root), PilotPreparation.Prepared);
        if (fault == "occupied") File.WriteAllText(saved, "unrelated file");
        else
        {
            var report = await session.PrepareAsync(setup.Job);
            Assert.True(session.Read().CanReview);
            if (fault == "damaged")
            {
                var bytes = File.ReadAllBytes(saved);
                bytes[^1] ^= 1;
                File.WriteAllBytes(saved, bytes);
            }
            else (report with { Request = report.Request with { Revision = report.Request.Revision + 1 } }).Publish(saved);
        }
        var hash = Hash(saved);
        if (fault != "stale") await Assert.ThrowsAsync<IOException>(() => session.PrepareAsync(setup.Job));
        var reopened = new PilotSettingsSession(setup.Build.Root, setup.Root);
        Assert.False(reopened.Read().CanReview);
        Assert.Throws<InvalidOperationException>(reopened.Review);
        Assert.Equal(hash, Hash(saved));
        Assert.Equal(before, setup.SelectionWithoutFeed());
    }

    [DeltaTheory]
    [InlineData("bad-signature")]
    [InlineData("withdraw")]
    [InlineData("tamper")]
    public async Task ManagedTransactionSettingsChecksFreshHeadAndNeverInstallsAnUnverifiedStage(string change)
    {
        using var setup = new ManagedSetup();
        _ = await setup.EnrollBundlesAsync(from: 2);
        await setup.LaunchAsync(setup.Profiles.Single());
        var session = setup.SettingsFeed();
        var before = setup.SelectionWithoutFeed();
        if (change == "bad-signature")
        {
            File.WriteAllBytes(Path.Combine(setup.SettingsSource, "manifest.sig"), new byte[64]);
            await Assert.ThrowsAsync<IOException>(() => session.PrepareAsync(setup.Job));
            Assert.Null(setup.Install.Read().Feed);
            Assert.False(session.Read().CanReview);
        }
        else
        {
            var report = await session.PrepareAsync(setup.Job);
            var reviewed = session.Review();
            if (change == "withdraw")
            {
                setup.WithdrawOffer();
                await Assert.ThrowsAsync<IOException>(() => session.ExecuteAsync(reviewed, setup.Job));
                Assert.True(setup.Install.Read().Feed?.Held);
                Assert.False(reviewed.IsCurrent(session.Read(), DateTimeOffset.UtcNow));
                Assert.Throws<InvalidOperationException>(session.Review);
            }
            else
            {
                var target = Path.Combine(setup.Root, "generations", report.Release.Digest, PilotInventory.DataFile);
                File.AppendAllText(target, "late change");
                Assert.Throws<InvalidDataException>(session.Review);
                await Assert.ThrowsAsync<IOException>(() => session.ExecuteAsync(reviewed, setup.Job));
            }
        }
        Assert.Equal(before, setup.SelectionWithoutFeed());
        Assert.Equal(2, session.Read().Selected);
    }
}
