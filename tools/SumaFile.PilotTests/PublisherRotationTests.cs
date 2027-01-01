using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        // The two disposable signers stay in the fixture. A new publisher
        // signs the original manifests without changing any generation bytes.
        internal PilotPublisherTicket Rotation(ECDsa next, ECDsa? current = null,
            Func<PilotPublisherManifest, PilotPublisherManifest>? modify = null)
        {
            var state = Install.Read();
            byte[] SignNext(byte[] data) => next.SignData(data, HashAlgorithmName.SHA256);
            var change = new PilotPublisherManifest(PilotInstallation.PublisherTarget,
                PilotInstallation.PublisherBinding(state), DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds(),
                next.ExportSubjectPublicKeyInfo(), SignNext(state.Selected.Manifest),
                state.Predecessor is { } prior ? SignNext(prior.Manifest) : null,
                state.Worker is { } worker ? SignNext(worker.Manifest) : null);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(modify?.Invoke(change) ?? change);
            return new(bytes, (current ?? _key).SignData(bytes, HashAlgorithmName.SHA256), SignNext(bytes));
        }

        internal PilotPublisherTicket ReuseFirstSigner(ECDsa? current = null) => Rotation(_key, current);
        internal FeedHandler OfferFrom(ECDsa signer, int sequence) => new(Path.Combine(Build.Root, "trial-source"),
            signer, JsonSerializer.Deserialize<PilotInventoryManifest>(Candidate.Manifest)! with { Sequence = sequence });
    }

    [Theory]
    [InlineData("old-signature")]
    [InlineData("new-signature")]
    [InlineData("selected")]
    [InlineData("unexpected-prior")]
    [InlineData("unexpected-worker")]
    [InlineData("scope")]
    [InlineData("expired")]
    [InlineData("binding")]
    [InlineData("same-key")]
    [InlineData("cancel")]
    [InlineData("replaced-journal")]
    public async Task ManagedTransactionPublisherRejectsInvalidTransition(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ticket = fault == "same-key" ? setup.ReuseFirstSigner() : setup.Rotation(next, modify: m => fault switch
        {
            "selected" => m with { SelectedSignature = setup.Baseline.Signature },
            "unexpected-prior" => m with { PredecessorSignature = m.SelectedSignature },
            "unexpected-worker" => m with { WorkerSignature = m.SelectedSignature },
            "scope" => m with { Target = PilotInstallation.WorkerTarget },
            "expired" => m with { Expires = 0 },
            "binding" => m with { Binding = new string('0', 64) },
            _ => m,
        });
        if (fault == "old-signature") ticket.CurrentSignature[0] ^= 1;
        if (fault == "new-signature") ticket.NextSignature[0] ^= 1;
        var before = setup.SelectionBytes();
        var generations = setup.GenerationNames();
        var failure = Record.Exception(() => setup.Install.RotatePublisher(setup.Build, ticket, setup.Ct, () =>
        {
            if (fault == "cancel") setup.Deadline.Cancel();
            else if (fault == "replaced-journal")
                FileRevision.PublishPilotRecord(Path.Combine(setup.Root, "selection.bin"), before);
            else Assert.Fail("Invalid publisher change reached commit.");
        }));
        if (fault == "cancel") Assert.IsAssignableFrom<OperationCanceledException>(failure);
        else if (fault == "replaced-journal") Assert.IsAssignableFrom<IOException>(failure);
        else Assert.IsType<InvalidDataException>(failure);
        Assert.Equal(before, setup.SelectionBytes());
        Assert.Equal(generations, setup.GenerationNames());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionPublisherReconcilesInterruptionAndBlocksRetiredKeys(bool committed)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        using var second = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var third = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var before = setup.Install.Read();
        var ticket = setup.Rotation(second);
        void Crash() => throw new IOException("Lost publisher maintenance coordinator.");
        Assert.Throws<IOException>(() => setup.Install.RotatePublisher(setup.Build, ticket, setup.Ct,
            beforeCommit: committed ? null : Crash, afterCommit: committed ? Crash : null));
        var pending = setup.Install.Read();
        Assert.Equal(committed ? second.ExportSubjectPublicKeyInfo() : setup.Publisher, pending.Publisher);
        Assert.Equal(before.Revision + (committed ? 1 : 0), pending.Revision);
        var selected = setup.Install.RotatePublisher(setup.Build, ticket, setup.Ct);
        Assert.Equal(before.Revision + 1, selected.Revision);
        Assert.Equal(before.Selected.Digest, selected.Selected.Digest);
        Assert.Equal(before.SequenceFloor, selected.SequenceFloor);
        var bytes = setup.SelectionBytes();
        setup.Install.RotatePublisher(setup.Build, ticket, setup.Ct);
        Assert.Equal(bytes, setup.SelectionBytes());

        var last = setup.Install.RotatePublisher(setup.Build, setup.Rotation(third, second), setup.Ct);
        Assert.Equal(2, last.Publishers!.Retired.Length);
        Assert.Throws<InvalidDataException>(() => setup.Install.RotatePublisher(setup.Build, ticket, setup.Ct));
        Assert.Throws<InvalidDataException>(() =>
            setup.Install.RotatePublisher(setup.Build, setup.ReuseFirstSigner(third), setup.Ct));
        Assert.Equal(last.Revision, setup.Install.Read().Revision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionPublisherRequiresNewerOfferAndFreshConsent(bool portable)
    {
        var location = portable ? PortableLocation() : null;
        using var setup = new ManagedSetup(location is null ? null : Path.Combine(location, "pilot-install"));
        if (portable) await setup.StartPortableAsync();
        else await setup.StartAsync();
        using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var priorHandler = setup.OfferUpdate();
        using var priorFeed = priorHandler.Open();
        var offered = await setup.Install.StageFeedAsync(setup.Build, priorFeed, true, setup.Ct);
        var stale = setup.Install.Consent(offered, DateTimeOffset.UtcNow.AddMinutes(2));
        var rotated = setup.Install.RotatePublisher(setup.Build, setup.Rotation(next), setup.Ct);
        Assert.True(rotated.Feed!.Held);
        Assert.Equal(offered.Sequence, rotated.Feed.Sequence);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            setup.Install.ActivateFeedAsync(setup.Build, priorFeed, offered, stale, setup.Ct));
        priorHandler.Offer = priorHandler.Offer with { Sequence = 5 };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.StageFeedAsync(setup.Build, priorFeed, true, setup.Ct));
        var handler = setup.OfferFrom(next, 3);
        using var feed = handler.Open();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct));
        Assert.Empty(handler.Requested);
        handler.Offer = handler.Offer with { Sequence = 4 };
        var release = await setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct);
        var consent = setup.Install.Consent(release, DateTimeOffset.UtcNow.AddMinutes(2));
        var after = await setup.Install.ActivateFeedAsync(setup.Build, feed, release, consent, setup.Ct,
            startupMode: portable ? "normal" : "fail");
        Assert.Equal(portable ? PilotPhase.Stable : PilotPhase.RolledBack, after.Phase);
        Assert.Equal(4, after.SequenceFloor);
        Assert.Equal(portable ? release.Digest : setup.Baseline.Digest, after.Selected.Digest);
        using var current = after.Selected.Verify(setup.Root, after.Publisher, 0);
        if (portable)
        {
            Assert.Equal(setup.Publisher, after.PortablePublisher);
            AssertPortableNeighbors(location!);
        }
    }

    [Fact]
    public async Task ManagedTransactionPublisherRequiresReattestedRollback()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.Equal(PilotPhase.Stable, state.Phase);
        Assert.NotNull(state.Retention);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bad = setup.Rotation(signer, modify: m => m with { PredecessorSignature = m.SelectedSignature });
        Assert.Throws<InvalidDataException>(() => setup.Install.RotatePublisher(setup.Build, bad, setup.Ct));
        var after = setup.Install.RotatePublisher(setup.Build, setup.Rotation(signer), setup.Ct);
        Assert.Null(after.Retention);
        Assert.Equal(state.Predecessor!.Digest, after.Predecessor!.Digest);
        using var rollback = after.Predecessor.Verify(setup.Root, after.Publisher, 0);
    }

    [WorkerRefreshTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManagedTransactionPublisherRequiresReattestedWorker(bool corrupt)
    {
        using var setup = new ManagedSetup();
        var worker = setup.SignWorker(await setup.EnrollWorkerAsync());
        setup.Install.RefreshWorker(setup.Build, worker, setup.Ct);
        using var signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var ticket = setup.Rotation(signer, modify: m => corrupt ? m with { WorkerSignature = worker.Signature } : m);
        if (corrupt)
        {
            Assert.Throws<InvalidDataException>(() => setup.Install.RotatePublisher(setup.Build, ticket, setup.Ct));
            Assert.True(setup.Install.ConfirmWorkerRefresh(setup.Build, worker));
            return;
        }
        var after = setup.Install.RotatePublisher(setup.Build, ticket, setup.Ct);
        Assert.Equal(worker.Manifest, after.Worker!.Manifest);
        Assert.True(setup.Install.ConfirmWorkerRefresh(setup.Build, after.Worker));
        Assert.Throws<InvalidDataException>(() => setup.Install.ConfirmWorkerRefresh(setup.Build, worker));
    }
}
