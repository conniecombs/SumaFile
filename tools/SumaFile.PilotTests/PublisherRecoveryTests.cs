using System.Security.Cryptography;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionPublisherRejectsInFlightOldFeed(bool duringBody)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var handler = setup.OfferUpdate();
        using var feed = handler.Open();
        var names = setup.GenerationNames();
        void Rotate() => setup.Install.RotatePublisher(setup.Build, setup.Rotation(next), setup.Ct);
        if (duringBody)
            handler.OnSecondObject = bytes => { Rotate(); return Task.FromResult(bytes); };
        else
            handler.BeforeSignature = () => { Rotate(); return Task.CompletedTask; };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct));
        var state = setup.Install.Read();
        Assert.Equal(duringBody, state.Feed?.Held == true);
        Assert.Equal(duringBody, handler.Requested.Count > 0);
        Assert.Equal(next.ExportSubjectPublicKeyInfo(), state.Publisher);
        Assert.Equal(names, setup.GenerationNames());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionPublisherCannotClearHoldOrRescue(bool rescue)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (rescue)
        {
            var extra = Path.Combine(setup.Root, "generations", setup.Baseline.Digest, "unrecognized.txt");
            var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct,
                cut: at => { if (at == PilotPhase.Committed) File.WriteAllText(extra, "retain"); });
            Assert.Equal(PilotPhase.Rescue, result.Phase);
            var change = setup.Rotation(signer);
            Assert.Throws<InvalidOperationException>(() => setup.Install.RotatePublisher(setup.Build, change, setup.Ct));
            Assert.Equal("retain", File.ReadAllText(extra));
            Assert.False((await setup.Install.RecoverAsync(setup.Build)).AllowsLaunch);
            return;
        }

        // Observing a hold changes trust even though no installation revision
        // or release floor changed. An older approval must not overwrite it.
        var stale = setup.Rotation(signer);
        var handler = setup.OfferUpdate();
        handler.Offer = handler.Offer with { Held = true };
        using var feed = handler.Open();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct));
        var before = setup.SelectionBytes();
        Assert.Throws<InvalidDataException>(() => setup.Install.RotatePublisher(setup.Build, stale, setup.Ct));
        Assert.Equal(before, setup.SelectionBytes());
        var updated = setup.Install.RotatePublisher(setup.Build, setup.Rotation(signer), setup.Ct);
        Assert.True(updated.Feed!.Held);
        Assert.Equal(handler.Offer.Sequence, updated.Feed.Sequence);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ManagedTransactionPublisherRechecksBeforeConfirming(bool marker)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ticket = setup.Rotation(next);
        setup.Install.RotatePublisher(setup.Build, ticket, setup.Ct);
        var before = setup.SelectionBytes();
        var path = marker ? Path.Combine(setup.Profiles.Single().Profile, "pilot-member.bin")
            : Path.Combine(setup.Root, "generations", setup.Baseline.Digest, PilotInventory.Executable);
        File.WriteAllText(path, "changed");
        Assert.Throws<InvalidDataException>(() => setup.Install.RotatePublisher(setup.Build, ticket, setup.Ct));
        Assert.Equal(before, setup.SelectionBytes());
    }
}
