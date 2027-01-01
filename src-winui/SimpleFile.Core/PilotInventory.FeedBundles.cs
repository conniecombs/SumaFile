namespace SimpleFile.Core;

internal sealed record PilotFeedPackages(PilotGeneration Build, Func<bool>? TransferBusy);

internal sealed partial class PilotInventory
{
    private static async Task<PilotFeedStage> FetchBundlesAsync(PilotFeedPackages packages, string install,
        string generations, PilotSelection state, PilotInventory? current, bool direct, PilotRelease release,
        PilotInventoryEntry[] files, PilotFeedTransport feed, Func<PendingGeneration, Task> publish, CancellationToken ct)
    {
        var index = await feed.ReadBundleIndexAsync(release.Digest, ct);
        var indexBytes = index.Manifest.Length + index.Signature.Length;
        // Both signed-offer reads count toward the minimum savings threshold.
        var metadata = indexBytes + 2L * (release.Manifest.Length + release.Signature.Length);
        var request = new BundleRequest(install, packages.Build, index, release.Digest, release.Sequence,
            metadata, packages.TransferBusy, ct);
        var plans = CheckPlans(request, state.Publisher, files);
        var prior = direct ? current : null;
        var (choices, reason) = ChooseBundles(plans, request, prior);
        if (current is not null && !direct) reason = "Outside direct baseline window";
        var estimate = metadata + choices.Peek().Length;
        long requested = metadata, received = 0;
        int attempts = 0;
        while (choices.TryPop(out var plan))
        {
            ct.ThrowIfCancellationRequested();
            var reused = CheckEntries(plan, files, prior);
            using var pending = new PendingGeneration(generations, files);
            // Bound the number of live compressed buffers as well as decoders.
            // No selection lock or admission fence is held while fetching.
            await PackageLane.WaitAsync(ct);
            try
            {
                attempts++;
                requested += plan.Length;
                using var body = new MemoryStream(checked((int)plan.Length));
                if (plan.Length > 0)
                {
                    var result = await feed.TryCopyBundleAsync(plan, body, ct);
                    received += result.Received;
                    if (!result.Verified) throw new BundleUnavailable();
                }
                Assemble(pending, plan, request, body, files, prior, reused);
            }
            catch (BundleUnavailable) when (choices.Count > 0)
            {
                reason = "Unusable " + plan.Kind + " payload";
                continue;
            }
            finally { PackageLane.Release(); }

            await publish(pending);
            var delivery = new PilotDelivery(plan.Kind, metadata, estimate, requested, attempts,
                request.PacedChunks, reason);
            return new(release, plan.Kind, received, reused.Keys.Sum(e => e.Length), reason, indexBytes, delivery);
        }
        throw Invalid();
    }
}
