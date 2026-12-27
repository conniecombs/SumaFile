namespace SimpleFile.Core;

// Track the signed manifest independently of local component choice. A hold
// may supersede the same sequence. Reopening it requires a higher sequence.
internal sealed record PilotFeedHead(long Sequence, string Digest, bool Held)
{
    internal static PilotFeedHead From(PilotRelease release, bool held) =>
        new(release.Sequence, release.ManifestHash(), held);

    internal void Require(PilotRelease release)
    {
        if (Held || this != From(release, false))
            throw new InvalidDataException("The signed update offer was withdrawn or changed.");
    }

    internal void RequireSuccessor(PilotFeedHead next)
    {
        if (next.Sequence < Sequence || (next.Sequence == Sequence && next != this && (Held || !next.Held)))
            throw new InvalidDataException("Conflicting or older signed update metadata.");
    }
}

internal sealed record PilotFeedOffer(PilotRelease Release, PilotFeedHead Head)
{
    internal long MetadataBytes => Release.Manifest.Length + Release.Signature.Length;
}

internal sealed partial class PilotInstallation
{
    // Record verified publisher decisions even on a cache miss or a failed
    // payload transfer. Admission and the selected generation are untouched.
    // No network waits occur under the launch fence or the selection lock.
    private async Task<PilotFeedOffer> ObserveAsync(PilotSelection expected, PilotFeedTransport feed,
        bool includeData, CancellationToken ct)
    {
        var offer = await PilotInventory.ReadOfferAsync(expected, feed, includeData, ct);
        using var writer = FileRevision.AcquirePilotTransitionLock(_root, "selection.lock");
        // Concurrent readers can finish out of order. Preserve the newest
        // decision even if a slower response carries the first signed hold.
        // A change to the installation itself invalidates the entire fetch.
        var current = Read();
        RequireUnchanged(expected with { Feed = current.Feed }, current);
        ct.ThrowIfCancellationRequested();
        current.Feed?.RequireSuccessor(offer.Head);
        if (current.Feed != offer.Head) Save(current with { Feed = offer.Head });
        offer.Head.Require(offer.Release);
        return offer;
    }

    private static void RequireUnchanged(PilotSelection expected, PilotSelection actual)
    {
        if (Fingerprint(actual) != Fingerprint(expected))
            throw new InvalidOperationException("The installation changed while fetching the update.");
    }

    internal async Task<PilotRelease> StageFeedAsync(PilotGeneration build, PilotFeedTransport feed,
        bool includeData, CancellationToken ct) =>
        (await StageFeedWithReportAsync(build, feed, includeData, ct)).Release;

    internal Task<PilotFeedStage> StageFeedWithReportAsync(PilotGeneration build, PilotFeedTransport feed,
        bool includeData, CancellationToken ct) => StageFeedCoreAsync(build, feed, includeData, null, ct);

    internal Task<PilotFeedStage> StageBundleFeedAsync(PilotGeneration build, PilotFeedTransport feed,
        bool includeData, CancellationToken ct, Func<bool>? transferBusy = null) =>
        StageFeedCoreAsync(build, feed, includeData, new(build, transferBusy), ct);

    private async Task<PilotFeedStage> StageFeedCoreAsync(PilotGeneration build, PilotFeedTransport feed,
        bool includeData, PilotFeedPackages? packages, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        ct = deadline.Token;
        ct.ThrowIfCancellationRequested();
        var state = Read();
        if (!state.AllowsLaunch || state.Runtime != build.Digest)
            throw new InvalidOperationException("The managed installation is unavailable.");
        using var current = PilotInventory.OpenFeedBase(_root, state);
        current?.RequireReaders(state.Version);
        var offer = await ObserveAsync(state, feed, includeData, ct);
        state = state with { Feed = offer.Head };
        var metadataBytes = offer.MetadataBytes;

        async Task RefreshAsync()
        {
            var latest = await ObserveAsync(state, feed, includeData, ct);
            latest.Head.Require(offer.Release);
            metadataBytes += latest.MetadataBytes;
        }

        var report = await PilotInventory.FetchAsync(_root, state, current, offer.Release, feed,
            RefreshAsync, () => RequireUnchanged(state, Read()), packages, ct);
        using var candidate = offer.Release.Verify(_root, state.Publisher, state.SequenceFloor);
        candidate.RequireReaders(state.Version);
        current?.Revalidate();
        RequireUnchanged(state, Read());
        ct.ThrowIfCancellationRequested();
        return report with { MetadataBytes = metadataBytes + report.MetadataBytes };
    }

    internal async Task<PilotSelection> ActivateFeedAsync(PilotGeneration build, PilotFeedTransport feed,
        PilotRelease target, PilotConsent consent, CancellationToken ct, string startupMode = "normal",
        Action<PilotPhase>? cut = null)
    {
        target = target.Snapshot();
        var state = Read();
        // An exact retry only reads its recorded outcome. Never contact the
        // feed to repeat a completed or interrupted activation.
        if (state.Consent?.Transaction != consent.Transaction)
        {
            if (!state.AllowsLaunch || state.Feed is null || state.Runtime != build.Digest ||
                state.Revision != consent.Revision || target.Digest != consent.Target ||
                Fingerprint(target) != consent.Artifact || !Authorized(consent))
                throw new InvalidOperationException("Consent or selection changed.");
            state.Feed.Require(target);
            using var deadline = Deadline(consent, ct, TimeSpan.FromSeconds(30));
            var latest = await ObserveAsync(state, feed, target.IncludeData, deadline.Token);
            latest.Head.Require(target);
        }
        return await ActivateCoreAsync(build, target, consent, ct, state.Feed, cut, "normal", startupMode);
    }
}

internal sealed partial class PilotInventory
{
    internal static async Task<PilotFeedOffer> ReadOfferAsync(PilotSelection state, PilotFeedTransport feed,
        bool includeData, CancellationToken ct)
    {
        var bytes = await feed.ReadManifestAsync(ct);
        var signature = await feed.ReadSignatureAsync(ct);
        var manifest = Authenticate(bytes, signature, state.Publisher, state.InstallId, state.SequenceFloor);
        var release = new PilotRelease(bytes, signature, includeData, ComputeDigest(includeData, bytes), manifest.Sequence);
        return new(release, PilotFeedHead.From(release, manifest.Held));
    }
}
