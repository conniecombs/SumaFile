using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData("withdrawn")]
    [InlineData("newer")]
    [InlineData("changed")]
    [InlineData("signature")]
    public async Task ManagedTransactionFeedRechecksConsentBeforeClosingAdmission(string change)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var localConsent = setup.Request();
        var handler = setup.OfferUpdate();
        using var feed = handler.Open();
        var release = await setup.Install.StageFeedAsync(setup.Build, feed, false, setup.Ct);
        var consent = setup.Install.Consent(release, DateTimeOffset.UtcNow.AddMinutes(2));
        var before = setup.SelectionWithoutFeed();
        var original = handler.Offer;
        var generations = setup.GenerationNames();
        handler.Requested.Clear();

        // Neither a pending offline request nor a direct retry can turn off
        // the fresh feed check, including after reopening the installation.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            setup.Install.ActivateAsync(setup.Build, setup.Candidate, localConsent, setup.Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            setup.Install.ActivateAsync(setup.Build, release, consent, setup.Ct));

        switch (change)
        {
            case "withdrawn": handler.Offer = original with { Held = true }; break;
            case "newer": handler.Offer = original with { Sequence = 4 }; break;
            case "changed": handler.Offer = original with { Expires = original.Expires + 1 }; break;
            case "signature": handler.BadSignature = true; break;
        }
        Task Activate() => setup.Install.ActivateFeedAsync(setup.Build, feed, release, consent, setup.Ct);
        await Assert.ThrowsAsync<InvalidDataException>(Activate);
        Assert.Equal(before, setup.SelectionWithoutFeed());
        Assert.Equal(generations, setup.GenerationNames());
        Assert.Empty(handler.Requested);
        Assert.False(setup.Supervisors.Single().HasExited);

        handler.Offer = original;
        handler.BadSignature = false;
        if (change is "withdrawn" or "newer")
        {
            // Replaying the original, correctly signed bytes cannot clear
            // the publisher's hold, even with a different component set.
            await Assert.ThrowsAsync<InvalidDataException>(Activate);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct));
            Assert.Empty(handler.Requested);
            handler.Offer = original with { Sequence = 5 };
            release = await setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct);
            consent = setup.Install.Consent(release, DateTimeOffset.UtcNow.AddMinutes(2));
        }

        var result = await setup.Install.ActivateFeedAsync(setup.Build, feed, release, consent, setup.Ct);
        Assert.True(result.Phase == PilotPhase.Stable, result.Result);
        Assert.Equal(release.Digest, result.Selected.Digest);
        var committed = setup.SelectionBytes();
        feed.Dispose();
        Assert.Equal(result.Revision, (await setup.Install.ActivateFeedAsync(
            setup.Build, feed, release, consent, setup.Ct)).Revision);
        Assert.Equal(committed, setup.SelectionBytes());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedTransactionFeedRemembersAChangedOfferWithoutTheRequestedComponent(bool held)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var handler = setup.OfferUpdate();
        using var feed = handler.Open();
        var original = handler.Offer;
        handler.Offer = original with
        {
            Held = held, Sequence = held ? original.Sequence : original.Sequence + 1,
            Files = original.Files.Where(f => f.Component == "app").ToArray(),
        };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct));
        var observed = setup.Install.Read().Feed;
        Assert.Equal(handler.Offer.Sequence, observed?.Sequence);
        Assert.Equal(held, observed?.Held);
        handler.Offer = original;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.StageFeedAsync(setup.Build, feed, false, setup.Ct));
        Assert.Empty(handler.Requested);
    }

    [Fact]
    public async Task ManagedTransactionFeedHonorsAHoldThatArrivesAfterConcurrentStaging()
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var withdrawal = setup.OfferUpdate();
        withdrawal.Offer = withdrawal.Offer with { Held = true };
        using var slow = withdrawal.Open();
        using var fast = setup.OfferUpdate().Open();
        PilotRelease? staged = null;
        withdrawal.BeforeSignature = async () =>
        {
            staged = await setup.Install.StageFeedAsync(setup.Build, fast, true, setup.Ct);
        };

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.StageFeedAsync(setup.Build, slow, true, setup.Ct));
        Assert.True(setup.Install.Read().Feed?.Held);
        Assert.Empty(withdrawal.Requested);
        Assert.NotNull(staged);
        Assert.Throws<InvalidDataException>(() => setup.Install.Consent(staged, DateTimeOffset.UtcNow.AddMinutes(1)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.StageFeedAsync(setup.Build, fast, true, setup.Ct));
    }

    [Fact]
    public async Task ManagedTransactionFeedRejectsOlderMetadataAfterAFailedDownload()
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var handler = setup.OfferUpdate();
        using var feed = handler.Open();
        var offer = handler.Offer;
        handler.Offer = offer with { Sequence = 4 };
        handler.OnSecondObject = _ => Task.FromResult(Array.Empty<byte>());
        Task Stage() => setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct);
        await Assert.ThrowsAsync<InvalidDataException>(Stage);
        handler.Requested.Clear();
        handler.Offer = offer;
        await Assert.ThrowsAsync<InvalidDataException>(Stage);
        Assert.Empty(handler.Requested);
        var state = setup.Install.Read();
        Assert.Equal(4, state.Feed?.Sequence);
        Assert.Equal(1, state.SequenceFloor);
        Assert.Equal(setup.Baseline.Digest, state.Selected.Digest);
        Assert.True(state.AllowsLaunch);
    }
}
