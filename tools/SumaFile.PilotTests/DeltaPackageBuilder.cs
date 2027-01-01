using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using static SimpleFile.Tests.DeltaBlocks;

namespace SimpleFile.Tests;

// Offline fixture packager. The private test key and encoder stay out of
// installation and recovery. Every plan goes directly to the same target.
internal static class DeltaPackageBuilder
{
    private sealed record Plan(PilotBundle Bundle, Block[] Blocks);

    internal static PilotBundleSet Create(PilotGeneration build, string directory, PilotRelease target,
        string targetRoot, IReadOnlyList<(PilotRelease Release, string Root)> baselines, ECDsa signer,
        bool segmented = false)
    {
        if (baselines.Count > 3 || baselines.Any(b => b.Release.Sequence >= target.Sequence) ||
            baselines.Select(b => b.Release.Digest).Distinct(StringComparer.Ordinal).Count() != baselines.Count)
            throw new InvalidDataException("Expected at most three distinct earlier generations.");
        if (FileCollection.OrdinaryPath(directory) != directory || SyncPaths.Under(directory, targetRoot) ||
            baselines.Any(b => SyncPaths.Under(directory, b.Root)))
            throw new InvalidDataException("Keep fixture packages outside their release inputs.");

        var pin = signer.ExportSubjectPublicKeyInfo();
        var files = ReadSource(target, targetRoot, pin, segmented, out var manifestTarget);
        var full = files.Select(Compress).ToArray();
        var plans = new List<Plan> { BuildPlan("full", null, full) };
        foreach (var (release, root) in baselines)
        {
            var inputs = ReadSource(release, root, pin, segmented, out var source);
            if (source.InstallId != manifestTarget.InstallId) throw new InvalidDataException("Different installation.");
            if (manifestTarget.DirectBases is not null && !manifestTarget.Lists(release))
                throw new InvalidDataException("Unlisted signed baseline.");
            var prior = inputs.ToDictionary(f => f.Entry.Path, StringComparer.Ordinal);
            var changed = new List<Block>();
            var patches = new List<Block>();
            for (var i = 0; i < files.Length; i++)
            {
                var current = files[i];
                prior.TryGetValue(current.Entry.Path, out var old);
                if (current.Entry == old?.Entry) continue;
                changed.Add(full[i]);
                patches.Add(ChooseBlock(build, old, current, full[i]));
            }

            var whole = BuildPlan("whole", release.Digest, [.. changed]);
            plans.Add(whole);
            if (patches.Any(b => b.Chunk.Codec is "zstd-dict-v1" or PilotPatchSegments.Codec))
            {
                var delta = BuildPlan("delta", release.Digest, [.. patches]);
                if (Cost(delta.Bundle) * 100 <= Cost(whole.Bundle) * 95) plans.Add(delta);
            }
        }

        var manifest = new PilotBundleManifest(segmented ? PilotInventory.BundleV2 : PilotInventory.BundleV1, target.Digest,
            plans.Select(p => p.Bundle).ToArray());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
        if (bytes.Length > PilotInventory.MaxBundleIndex || plans.Any(p => p.Bundle.Length > PilotInventory.MaxBundleBody))
            throw new InvalidDataException("The package exceeds the pilot budget.");
        PilotInventory.CheckDirectory(Path.GetDirectoryName(directory) ?? throw new InvalidDataException());
        Directory.CreateDirectory(directory);
        PilotInventory.CheckDirectory(directory);
        using var output = FileRevision.HoldFolder(directory, FileRevision.Read(directory));
        foreach (var plan in plans.DistinctBy(p => p.Bundle.Sha256))
        {
            if (plan.Bundle.Length == 0) continue;
            var path = Path.Combine(directory, plan.Bundle.Sha256 + ".bin");
            if (File.Exists(path))
            {
                using var existing = FileRevision.OpenOrdinaryFile(path);
                if (!FileRevision.IsPlainInventoryFile(existing.SafeFileHandle) || existing.Length != plan.Bundle.Length ||
                    Convert.ToHexStringLower(SHA256.HashData(existing)) != plan.Bundle.Sha256)
                    throw new InvalidDataException("Damaged existing fixture bundle.");
                continue;
            }
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            foreach (var block in plan.Blocks) stream.Write(block.Bytes);
        }
        return new(bytes, signer.SignData(bytes, HashAlgorithmName.SHA256));
    }

    private static Input[] ReadSource(PilotRelease release, string root, byte[] pin, bool segmented,
        out PilotInventoryManifest manifest)
    {
        release = release.Snapshot();
        (manifest, var selected) = PilotInventory.VerifyReleaseMetadata(release, pin);
        PilotInventory.CheckDirectory(root);
        using var folder = FileRevision.HoldFolder(root, FileRevision.Read(root));
        var entries = manifest.Files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
        var names = Directory.EnumerateFileSystemEntries(root).Take(entries.Length + 1)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal);
        if (!names.SequenceEqual(entries.Select(f => f.Path), StringComparer.Ordinal))
            throw new InvalidDataException("Unexpected files in the fixture source.");
        var result = new List<Input>();
        if (selected.Sum(file => file.Length) > PilotInventory.MaxBundleOutput)
            throw new InvalidDataException("Generation exceeds the pilot reconstruction budget.");
        foreach (var entry in entries)
        {
            if (entry.Length > (segmented ? PilotPatchSegments.MaxFile : PilotDeltaWorker.MaxBytes))
                throw new InvalidDataException("Use ordinary full staging for files outside the bundle budget.");
            using var file = PilotInventory.OpenChecked(root, entry);
            if (!selected.Contains(entry)) continue;
            var bytes = new byte[checked((int)entry.Length)];
            file.ReadExactly(bytes);
            result.Add(new(entry, bytes));
        }
        return [.. result];
    }

    private static Block ChooseBlock(PilotGeneration build, Input? old, Input current, Block whole)
    {
        if (!build.HasDelta || old is null || old.Entry.Component != current.Entry.Component ||
            !Eligible(old.Bytes.Length, current.Bytes.Length) &&
            !PilotPatchSegments.Eligible(old.Bytes.Length, current.Bytes.Length)) return whole;

        Block patch;
        try { patch = Encode(build, old, current); }
        catch (Exception error) when (error is InvalidDataException or IOException or TimeoutException)
        { return whole; } // No bounded frame available. Unknown process exit still aborts.
        if (!PreferPatch(whole, patch)) return whole;
        VerifyPatch(build, old, current, patch);
        return patch;
    }

    private static Plan BuildPlan(string kind, string? basis, Block[] blocks)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var block in blocks) hash.AppendData(block.Bytes);
        return new(new(kind, basis, blocks.Sum(b => (long)b.Bytes.Length), Convert.ToHexStringLower(hash.GetHashAndReset()),
            blocks.Select(b => b.Chunk).ToArray()), blocks);
    }

    private static long Cost(PilotBundle plan) => plan.Length + JsonSerializer.SerializeToUtf8Bytes(plan).LongLength;
}
