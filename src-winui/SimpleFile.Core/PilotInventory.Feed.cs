namespace SimpleFile.Core;

internal sealed partial class PilotInstallation
{
    // Staging confers no consent and cannot launch, drain or select a build.
    // Keep all network waits outside the launch fence and selection lock.
    internal async Task<PilotRelease> StageFeedAsync(PilotGeneration build, PilotFeedTransport feed,
        bool includeData, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        ct = deadline.Token;
        ct.ThrowIfCancellationRequested();
        var state = Read();
        if (!state.AllowsLaunch || state.Runtime != build.Digest)
            throw new InvalidOperationException("The managed installation is unavailable.");
        using var current = state.Selected.Verify(_root, state.Publisher, state.Selected.Sequence - 1);
        current.RequireReaders(state.Version);

        void RequireCurrent()
        {
            if (Fingerprint(Read()) != Fingerprint(state))
                throw new InvalidOperationException("The installation changed while fetching the update.");
        }

        var release = await current.FetchAsync(state, feed, includeData, RequireCurrent, ct);
        using var candidate = release.Verify(_root, state.Publisher, state.SequenceFloor);
        candidate.RequireReaders(state.Version);
        RequireCurrent();
        ct.ThrowIfCancellationRequested();
        return release;
    }
}

internal sealed partial class PilotInventory
{
    // The selected inventory pins the installation and generations directory.
    // Only the local protected selection provides the key and sequence floor.
    internal async Task<PilotRelease> FetchAsync(PilotSelection state, PilotFeedTransport feed,
        bool includeData, Action requireCurrent, CancellationToken ct)
    {
        var bytes = await feed.ReadManifestAsync(ct);
        var signature = await feed.ReadSignatureAsync(ct);
        var (manifest, selected) = Authenticate(bytes, signature, state.Publisher, InstallId,
            state.SequenceFloor, includeData);
        var release = new PilotRelease(bytes, signature, includeData, ComputeDigest(includeData, bytes), manifest.Sequence);
        var generations = Path.Combine(_install, "generations");
        var destination = Path.Combine(generations, release.Digest);
        // Even a cache hit is opened and verified by the caller before use.
        if (Directory.Exists(destination)) return release;

        using var pending = new PendingGeneration(generations, selected);
        foreach (var entry in selected)
        {
            ct.ThrowIfCancellationRequested();
            using var output = pending.Create(entry);
            await feed.CopyPayloadAsync(entry, output, ct);
            output.Flush(flushToDisk: true);
        }

        // A withdrawal or changed offer during the download requires a fresh check.
        var latest = await feed.ReadManifestAsync(ct);
        var proof = await feed.ReadSignatureAsync(ct);
        if (!bytes.AsSpan().SequenceEqual(latest)) throw Invalid();
        Authenticate(latest, proof, state.Publisher, InstallId, state.SequenceFloor, includeData);
        using var writer = FileRevision.AcquirePilotTransitionLock(_install, "selection.lock");
        pending.Publish(destination, ct, () =>
        {
            requireCurrent();
            if (manifest.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw Invalid();
        });
        return release;
    }
}
