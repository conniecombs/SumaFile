namespace SimpleFile.Core;

// Signed metadata supplies the ordered entry table. The body has no paths or
// archive headers. Only the independently verified target can name an output.
internal sealed record PilotBundleSet(byte[] Manifest, byte[] Signature);
internal sealed record PilotBundleManifest(string Format, string Target, PilotBundle[] Plans);
internal sealed record PilotBundle(string Kind, string? Base, long Length, string Sha256, PilotChunk[] Entries);
internal sealed record PilotChunk(string Path, string Codec, int Length, string Sha256,
    long BaseLength = 0, string? BaseSha256 = null);
internal sealed record PilotDelivery(string Kind, long MetadataBytes, long EstimatedBytes,
    long RequestedBytes, int Attempts, int PacedChunks, string? FallbackReason);

internal sealed partial class PilotInventory
{
    internal const int MaxBundleIndex = 64 * 1024;
    internal const int MaxBundleBody = 5 * (MaxInput + 65536);
    internal const int MaxBundleOutput = 5 * MaxInput;
    internal const string BundleV1 = "sumafile/pilot-bundles/v1";
    internal const string BundleV2 = "sumafile/pilot-bundles/v2";
    private const int MaxInput = PilotDeltaWorker.MaxBytes;
    private static readonly SemaphoreSlim PackageLane = new(1, 1);
    internal PilotDelivery? Delivery { get; private set; }
    internal List<PilotWorkerUsage> DecoderRuns { get; } = [];

    private sealed record BundleRequest(string Install, PilotGeneration Build, PilotBundleSet Bundles, string Target,
        long Sequence, long MetadataBytes, Func<bool>? TransferBusy, CancellationToken Token)
    {
        internal List<PilotWorkerUsage> DecoderRuns { get; } = [];
        internal int PacedChunks { get; private set; }
        internal void Pace()
        {
            Token.ThrowIfCancellationRequested();
            if (TransferBusy?.Invoke() != true) return;
            // One low-priority decoder at a time. Yield between 64 KiB writes
            // when the caller reports contention. This is a fixture budget.
            PacedChunks++;
            if (Token.WaitHandle.WaitOne(4)) Token.ThrowIfCancellationRequested();
        }
    }

    internal static PilotInventory StageBundles(PilotGeneration build, string install, string directory,
        PilotRelease target, PilotBundleSet bundles, byte[] publisher, long floor, PilotRelease? previous,
        Func<bool>? transferBusy = null, CancellationToken ct = default)
    {
        if (directory is null || publisher is not { Length: > 0 and <= 256 } ||
            bundles.Manifest is not { Length: > 0 and <= MaxBundleIndex } ||
            bundles.Signature is not { Length: 64 }) throw Invalid();
        publisher = [.. publisher];
        previous = previous is { Manifest.Length: > 0 and <= 16384, Signature.Length: 64 }
            ? previous.Snapshot() : null;
        target = target.Snapshot();
        bundles = new([.. bundles.Manifest], [.. bundles.Signature]);
        var overhead = target.Manifest.Length + target.Signature.Length + bundles.Manifest.Length + bundles.Signature.Length;
        var request = new BundleRequest(install, build, bundles, target.Digest, target.Sequence, overhead, transferBusy, ct);
        PackageLane.Wait(ct);
        try
        {
            return new(install, directory, target.Manifest, target.Signature, publisher, floor,
                target.IncludeData, previous, request: request);
        }
        finally { PackageLane.Release(); }
    }

    private static PilotBundle[] CheckPlans(BundleRequest request, byte[] key, PilotInventoryEntry[] selected)
    {
        var set = request.Bundles;
        var list = Verify<PilotBundleManifest>(set.Manifest, set.Signature, key);
        var segmented = list.Format == BundleV2;
        var limit = segmented ? PilotPatchSegments.MaxFile : MaxInput;
        if (list.Format is not (BundleV1 or BundleV2) || list.Target != request.Target ||
            list.Plans is not { Length: >= 1 and <= 7 } || selected.Any(e => e.Length > limit) ||
            selected.Sum(e => e.Length) > MaxBundleOutput)
            throw Invalid();
        var seen = new HashSet<(string Kind, string? Base)>();
        foreach (var plan in list.Plans)
        {
            if (plan is null || !seen.Add((plan.Kind, plan.Base)) || plan.Kind is not ("full" or "whole" or "delta") ||
                (plan.Kind == "full" ? plan.Base is not null : !IsDigest(plan.Base) || plan.Base == request.Target) ||
                !IsDigest(plan.Sha256) || plan.Entries is not { Length: <= 5 }) throw Invalid();
            string? last = null;
            foreach (var part in plan.Entries)
            {
                if (part is null || selected.SingleOrDefault(e => e.Path == part.Path) is not { } file ||
                    string.CompareOrdinal(last, part.Path) >= 0 || part.Length <= 0 ||
                    part.Length > Math.Max(MaxInput, file.Length) + 65536 ||
                    !IsDigest(part.Sha256) || part.Codec is not { Length: > 0 and <= 40 }) throw Invalid();
                last = part.Path;
                if (part.Codec == "br-v1")
                {
                    if (part.BaseLength != 0 || part.BaseSha256 is not null) throw Invalid();
                }
                else if (plan.Kind != "delta" || !IsDigest(part.BaseSha256)) throw Invalid();
                else if (part.Codec == PilotPatchSegments.Codec)
                {
                    if (!segmented || !PilotPatchSegments.Eligible(part.BaseLength, file.Length)) throw Invalid();
                }
                else if (part.BaseLength is <= 0 or > MaxInput || part.Length > MaxInput || file.Length > MaxInput)
                    throw Invalid();
            }
            if (plan.Length > MaxBundleBody || plan.Length != plan.Entries.Sum(e => (long)e.Length) ||
                (plan.Length == 0 && plan.Sha256 != Hash([])) ||
                (plan.Kind == "full" && plan.Entries.Length != selected.Length)) throw Invalid();
        }
        if (!seen.Contains(("full", null)) || seen.Count(s => s.Kind == "whole") > 3 ||
            seen.Any(s => s.Kind == "delta" && !seen.Contains(("whole", s.Base)))) throw Invalid();
        return list.Plans;
    }

    private static (Stack<PilotBundle> Choices, string? Reason) ChooseBundles(
        PilotBundle[] plans, BundleRequest request, PilotInventory? prior)
    {
        var metadata = request.MetadataBytes;
        var full = plans.Single(p => p.Kind == "full");
        var choices = new Stack<PilotBundle>();
        choices.Push(full);
        string? reason = null;
        if (prior is null) reason = "No verified base";
        else if (plans.SingleOrDefault(p => p.Kind == "whole" && p.Base == prior.Digest) is { } whole)
        {
            // Exact direct bases only. Never feed one candidate into another.
            if (whole.Length == 0 || SavesFivePercent(whole, full)) choices.Push(whole);
            if (plans.SingleOrDefault(p => p.Kind == "delta" && p.Base == prior.Digest) is { } hybrid)
            {
                if (!request.Build.HasDelta ||
                    hybrid.Entries.Any(e => e.Codec is not ("br-v1" or "zstd-dict-v1" or PilotPatchSegments.Codec)))
                    reason = "Unsupported decoder";
                else if (SavesFivePercent(hybrid, choices.Peek()))
                {
                    // Keep the direct whole-file repair available even when
                    // it was too close to full size for the initial choice.
                    if (choices.Peek() == full && whole.Length < full.Length) choices.Push(whole);
                    choices.Push(hybrid);
                }
            }
        }
        else reason = "Outside direct baseline window";

        return (choices, reason);

        bool SavesFivePercent(PilotBundle a, PilotBundle b) =>
            (a.Length + metadata) * 100 <= (b.Length + metadata) * 95;
    }

    private void StagePackages(BundleRequest request, string source, string generations,
        PilotInventoryEntry[] selected, PilotInventory? prior, byte[] key)
    {
        // Authenticate the complete set before considering fallback. A missing
        // base is recoverable. A failed signature never grants another route.
        var plans = CheckPlans(request, key, selected);
        var metadata = request.MetadataBytes;
        request.Token.ThrowIfCancellationRequested();
        if (Directory.Exists(Root))
        {
            Delivery = new("existing", metadata, metadata, metadata, 0, 0, null);
            return; // Constructor still pins and verifies the complete generation.
        }
        var (choices, reason) = ChooseBundles(plans, request, prior);
        CheckDirectory(source);
        if (SyncPaths.Under(source, generations)) throw Invalid();
        var directories = new Stack<IDisposable>();
        var estimate = metadata + choices.Peek().Length;
        long requested = metadata;
        var attempts = 0;
        try
        {
            foreach (var directory in Ancestors(source)) directories.Push(PinFolder(directory));
            while (choices.TryPop(out var plan))
            {
                request.Token.ThrowIfCancellationRequested();
                attempts++;
                requested += plan.Length;
                try
                {
                    var reused = CheckEntries(plan, selected, prior);
                    using var body = OpenBody(source, plan);
                    using var pending = new PendingGeneration(generations, selected);
                    Assemble(pending, plan, request, body, selected, prior, reused);
                    pending.Publish(Root, request.Token);
                    DecoderRuns.AddRange(request.DecoderRuns);
                    ReusedBytes = reused.Keys.Sum(f => f.Length);
                    PayloadBytes = plan.Length;
                    FellBack = reason is not null;
                    Delivery = new(plan.Kind, metadata, estimate, requested, attempts, request.PacedChunks, reason);
                    return;
                }
                catch (BundleUnavailable) when (choices.Count > 0)
                {
                    reason = "Unusable " + plan.Kind + " payload";
                }
            }
            throw Invalid();
        }
        finally { foreach (var dir in directories) dir.Dispose(); }
    }

    // Only a payload/decoder failure may try a larger signed representation.
    // Never retry a staging, publication, cancellation or trust failure.
    private sealed class BundleUnavailable(Exception? cause = null)
        : IOException("Cannot reconstruct the authenticated payload.", cause);

    private static FileStream? OpenBody(string source, PilotBundle plan)
    {
        if (plan.Length == 0) return null;
        try { return OpenChecked(source, new("bundle", plan.Sha256 + ".bin", plan.Length, plan.Sha256)); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        { throw new BundleUnavailable(e); }
    }
}
