using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;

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
    private const int MaxInput = PilotDeltaWorker.MaxBytes;
    private static readonly SemaphoreSlim PackageLane = new(1, 1);
    internal PilotDelivery? Delivery { get; private set; }
    internal List<PilotWorkerUsage> DecoderRuns { get; } = [];

    private sealed record BundleRequest(PilotGeneration Build, PilotBundleSet Bundles, string Target,
        long Sequence, long MetadataBytes, Func<bool>? TransferBusy, CancellationToken Token)
    {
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
            bundles.Manifest is not { Length: > 0 and <= 65536 } ||
            bundles.Signature is not { Length: 64 }) throw Invalid();
        publisher = [.. publisher];
        previous = previous is { Manifest.Length: > 0 and <= 16384, Signature.Length: 64 }
            ? previous.Snapshot() : null;
        target = target.Snapshot();
        bundles = new([.. bundles.Manifest], [.. bundles.Signature]);
        var overhead = target.Manifest.Length + target.Signature.Length + bundles.Manifest.Length + bundles.Signature.Length;
        var request = new BundleRequest(build, bundles, target.Digest, target.Sequence, overhead, transferBusy, ct);
        PackageLane.Wait(ct);
        try
        {
            return new(install, directory, target.Manifest, target.Signature, publisher, floor,
                target.IncludeData, previous, request: request);
        }
        finally { PackageLane.Release(); }
    }

    private static bool IsDigest(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitLower);

    private PilotBundle[] CheckPlans(BundleRequest request, byte[] key, PilotInventoryEntry[] selected)
    {
        var set = request.Bundles;
        var list = Verify<PilotBundleManifest>(set.Manifest, set.Signature, key);
        if (list.Format != "sumafile/pilot-bundles/v1" || list.Target != Digest ||
            list.Plans is not { Length: >= 1 and <= 7 } || selected.Any(e => e.Length > MaxInput))
            throw Invalid();
        var seen = new HashSet<(string Kind, string? Base)>();
        foreach (var plan in list.Plans)
        {
            if (plan is null || !seen.Add((plan.Kind, plan.Base)) || plan.Kind is not ("full" or "whole" or "delta") ||
                (plan.Kind == "full" ? plan.Base is not null : !IsDigest(plan.Base) || plan.Base == Digest) ||
                !IsDigest(plan.Sha256) || plan.Entries is not { Length: <= 5 }) throw Invalid();
            string? last = null;
            foreach (var part in plan.Entries)
            {
                if (part is null || !selected.Any(e => e.Path == part.Path) ||
                    string.CompareOrdinal(last, part.Path) >= 0 || part.Length is <= 0 or > MaxInput + 65536 ||
                    !IsDigest(part.Sha256) || part.Codec is not { Length: > 0 and <= 40 }) throw Invalid();
                last = part.Path;
                if (part.Codec == "br-v1")
                {
                    if (part.BaseLength != 0 || part.BaseSha256 is not null) throw Invalid();
                }
                else if (plan.Kind != "delta" || !IsDigest(part.BaseSha256) ||
                    part.BaseLength is <= 0 or > MaxInput || part.Length > MaxInput) throw Invalid();
            }
            if (plan.Length != plan.Entries.Sum(e => (long)e.Length) ||
                (plan.Kind == "full" && plan.Entries.Length != selected.Length)) throw Invalid();
        }
        if (!seen.Contains(("full", null)) || seen.Count(s => s.Kind == "whole") > 3 ||
            seen.Any(s => s.Kind == "delta" && !seen.Contains(("whole", s.Base)))) throw Invalid();
        return list.Plans;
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
                if (!request.Build.HasDelta || hybrid.Entries.Any(e => e.Codec is not ("br-v1" or "zstd-dict-v1")))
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

        bool SavesFivePercent(PilotBundle a, PilotBundle b) =>
            (a.Length + metadata) * 100 <= (b.Length + metadata) * 95;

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
                    Assemble(plan, request, source, generations, selected, prior);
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
        if (plan.Length == 0)
        {
            if (plan.Sha256 != Hash([])) throw Invalid();
            return null;
        }
        try { return OpenChecked(source, new("bundle", plan.Sha256 + ".bin", plan.Length, plan.Sha256)); }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        { throw new BundleUnavailable(e); }
    }

    private void Assemble(PilotBundle plan, BundleRequest request, string directory, string generations,
        PilotInventoryEntry[] selected, PilotInventory? prior)
    {
        var reused = plan.Base is null ? [] : prior!._files.Where(f => selected.Contains(f.Entry))
            .ToDictionary(f => f.Entry, f => f.File);
        var changed = selected.Where(e => !reused.ContainsKey(e)).OrderBy(e => e.Path, StringComparer.Ordinal).ToArray();
        if (!changed.Select(e => e.Path).SequenceEqual(plan.Entries.Select(e => e.Path))) throw Invalid();
        using var body = OpenBody(directory, plan);
        Stream Reconstruct(PilotInventoryEntry file)
        {
            var index = Array.IndexOf(changed, file);
            var part = plan.Entries[index];
            request.Token.ThrowIfCancellationRequested();
            var compressed = new byte[part.Length];
            body!.Position = plan.Entries.Take(index).Sum(p => (long)p.Length);
            body.ReadExactly(compressed);
            if (Hash(compressed) != part.Sha256) throw new BundleUnavailable();
            byte[] output;
            if (part.Codec == "br-v1")
            {
                output = new byte[(int)file.Length];
                using var decoder = new BrotliDecoder();
                if (decoder.Decompress(compressed, output, out var consumed, out var written) != OperationStatus.Done ||
                    consumed != compressed.Length || written != output.Length) throw new BundleUnavailable();
            }
            else
            {
                var basis = prior!._files.SingleOrDefault(f => f.Entry.Path == file.Path);
                if (basis.File is null || basis.Entry.Length != part.BaseLength ||
                    basis.Entry.Sha256 != part.BaseSha256) throw new BundleUnavailable();
                var bytes = new byte[(int)part.BaseLength];
                basis.File.Position = 0;
                basis.File.ReadExactly(bytes);
                if (Hash(bytes) != part.BaseSha256) throw new BundleUnavailable();
                try
                {
                    output = PilotInstallation.DecodeForInstall(_install, request.Build, bytes, compressed, (int)file.Length,
                        request.Token, DecoderRuns.Add);
                }
                catch (Exception e) when (e is InvalidDataException or TimeoutException or IOException)
                {
                    request.Token.ThrowIfCancellationRequested();
                    throw new BundleUnavailable(e);
                }
            }
            if (output.LongLength != file.Length || Hash(output) != file.Sha256) throw new BundleUnavailable();
            return new MemoryStream(output, writable: false);
        }
        Prepare(generations, selected, [], reused, Reconstruct, request);
        ReusedBytes = reused.Keys.Sum(f => f.Length);
        PayloadBytes = plan.Length;
    }
}
