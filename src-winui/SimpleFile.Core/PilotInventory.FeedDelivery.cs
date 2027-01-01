namespace SimpleFile.Core;

// Counts HTTP body bytes read, including discarded bundle attempts. Activation has a
// separate consent-time refresh. A cache hit still reads signed metadata.
internal sealed record PilotFeedStage(PilotRelease Release, string Kind, long PayloadBytes, long ReusedBytes,
    string? FallbackReason = null, long MetadataBytes = 0, PilotDelivery? Delivery = null)
{
    internal long DownloadedBytes => PayloadBytes + MetadataBytes;
}

internal sealed partial class PilotInventory
{
    // Damaged local files permit a full fetch. Invalid publisher evidence,
    // an expired inventory or a different installation never does.
    internal static PilotInventory? OpenFeedBase(string install, PilotSelection state)
    {
        var selected = state.Selected.Snapshot();
        if (selected.Sequence < 1 || selected.Sequence > state.SequenceFloor ||
            InstallIdentity(install) != state.InstallId) throw Invalid();
        VerifyFeedRelease(selected, state, selected.Sequence - 1);
        return OpenPredecessor(install, selected, state.Publisher, state.SequenceFloor);
    }

    private static (PilotInventoryManifest Manifest, PilotInventoryEntry[] Files) VerifyFeedRelease(
        PilotRelease release, PilotSelection state, long floor)
    {
        var metadata = VerifyReleaseMetadata(release, state.Publisher);
        if (metadata.Manifest.InstallId != state.InstallId || metadata.Manifest.Sequence <= floor) throw Invalid();
        return metadata;
    }

    internal static async Task<PilotFeedStage> FetchAsync(string install, PilotSelection state,
        PilotInventory? current, PilotRelease release, PilotFeedTransport feed, Func<Task> refresh,
        Action requireCurrent, PilotFeedPackages? packages, CancellationToken ct)
    {
        release = release.Snapshot();
        var (manifest, files) = VerifyFeedRelease(release, state, state.SequenceFloor);
        if (state.Feed != PilotFeedHead.From(release, false) ||
            current is not null && (current.Digest != state.Selected.Digest || current._install != install))
            throw Invalid();

        using var pins = current is null ? new GenerationPins(install, state.InstallId, create: true) : null;
        var generations = Path.Combine(install, "generations");
        var destination = Path.Combine(generations, release.Digest);
        // The caller verifies cache hits through the same final inventory check.
        if (Directory.Exists(destination)) return new(release, "existing", 0, 0);

        async Task PublishAsync(PendingGeneration pending)
        {
            await refresh();
            current?.Revalidate();
            using var writer = FileRevision.AcquirePilotTransitionLock(install, "selection.lock");
            pending.Publish(destination, ct, () =>
            {
                requireCurrent();
                if (manifest.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()) throw Invalid();
            });
        }

        var direct = manifest.Lists(state.Selected);
        if (packages is not null)
            return await FetchBundlesAsync(packages, install, generations, state, current, direct, release,
                files, feed, PublishAsync, ct);

        var reused = ReusableFiles(direct ? current : null, files);
        var buffer = new byte[64 * 1024];
        long payloadBytes = 0, reusedBytes = 0;
        using var pending = new PendingGeneration(generations, files);
        foreach (var entry in files)
        {
            ct.ThrowIfCancellationRequested();
            using var output = pending.Create(entry);
            if (reused.TryGetValue(entry, out var input))
            {
                CopyWholeFile(input, output, entry.Length, buffer, ct);
                reusedBytes += entry.Length;
            }
            else
            {
                await feed.CopyPayloadAsync(entry, output, ct);
                payloadBytes += output.Length;
            }
            output.Flush(flushToDisk: true);
        }
        await PublishAsync(pending);
        string? reason = current is null ? "No verified base"
            : manifest.DirectBases is not null && !direct ? "Outside direct baseline window" : null;
        return new(release, reusedBytes > 0 ? "whole" : "full", payloadBytes, reusedBytes, reason);
    }
}
