using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;

namespace SimpleFile.Tests;

// Offline fixture packager. The private test key and encoder stay out of
// installation and recovery. Every plan goes directly to the same target.
internal static class DeltaPackageBuilder
{
    private sealed record Input(PilotInventoryEntry Entry, byte[] Bytes);
    private sealed record Block(PilotChunk Chunk, byte[] Bytes);
    private sealed record Plan(PilotBundle Bundle, Block[] Blocks);

    internal static PilotBundleSet Create(PilotGeneration build, string directory, PilotRelease target,
        string targetRoot, IReadOnlyList<(PilotRelease Release, string Root)> baselines, ECDsa signer)
    {
        if (baselines.Count > 3 || baselines.Any(b => b.Release.Sequence >= target.Sequence) ||
            baselines.Select(b => b.Release.Digest).Distinct(StringComparer.Ordinal).Count() != baselines.Count)
            throw new InvalidDataException("Expected at most three distinct earlier generations.");
        if (FileCollection.OrdinaryPath(directory) != directory || SyncPaths.Under(directory, targetRoot) ||
            baselines.Any(b => SyncPaths.Under(directory, b.Root)))
            throw new InvalidDataException("Keep fixture packages outside their release inputs.");

        var pin = signer.ExportSubjectPublicKeyInfo();
        var files = ReadSource(target, targetRoot, pin, out var install);
        var full = files.Select(Compress).ToArray();
        var plans = new List<Plan> { BuildPlan("full", null, full) };
        foreach (var (release, root) in baselines)
        {
            var inputs = ReadSource(release, root, pin, out var sourceInstall);
            if (sourceInstall != install) throw new InvalidDataException("Different installation.");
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
            if (patches.Any(b => b.Chunk.Codec == "zstd-dict-v1"))
            {
                var delta = BuildPlan("delta", release.Digest, [.. patches]);
                if (Cost(delta.Bundle) * 100 <= Cost(whole.Bundle) * 95) plans.Add(delta);
            }
        }

        var manifest = new PilotBundleManifest("sumafile/pilot-bundles/v1", target.Digest,
            plans.Select(p => p.Bundle).ToArray());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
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

    private static Input[] ReadSource(PilotRelease release, string root, byte[] pin, out string install)
    {
        release = release.Snapshot();
        var manifest = PilotInventory.Verify<PilotInventoryManifest>(release.Manifest, release.Signature, pin);
        PilotInventory.CheckEntries(manifest.Files);
        if (manifest.Version != 1 || manifest.Target != "sumafile/pilot-trial/windows-x64" || manifest.Held ||
            manifest.Expires <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || manifest.InstallId is not { Length: 64 } ||
            manifest.Sequence <= 0 || manifest.Sequence != release.Sequence ||
            PilotInventory.ComputeDigest(release.IncludeData, release.Manifest) != release.Digest ||
            release.IncludeData && !manifest.Files.Any(f => f.Path == PilotInventory.DataFile))
            throw new InvalidDataException("Invalid signed release selection.");

        install = manifest.InstallId;
        PilotInventory.CheckDirectory(root);
        using var folder = FileRevision.HoldFolder(root, FileRevision.Read(root));
        var entries = manifest.Files.OrderBy(f => f.Path, StringComparer.Ordinal).ToArray();
        var names = Directory.EnumerateFileSystemEntries(root).Take(entries.Length + 1)
            .Select(Path.GetFileName).Order(StringComparer.Ordinal);
        if (!names.SequenceEqual(entries.Select(f => f.Path), StringComparer.Ordinal))
            throw new InvalidDataException("Unexpected files in the fixture source.");
        var result = new List<Input>();
        foreach (var entry in entries)
        {
            if (entry.Length > PilotDeltaWorker.MaxBytes)
                throw new InvalidDataException("Use ordinary full staging for files outside the bundle budget.");
            using var file = PilotInventory.OpenChecked(root, entry);
            if (!release.IncludeData && entry.Component != "app") continue;
            var bytes = new byte[checked((int)entry.Length)];
            file.ReadExactly(bytes);
            result.Add(new(entry, bytes));
        }
        return [.. result];
    }

    private static Block Compress(Input input)
    {
        using var stream = new MemoryStream();
        using (var encoder = new BrotliStream(stream, CompressionLevel.Optimal, leaveOpen: true))
            encoder.Write(input.Bytes);
        var bytes = stream.ToArray();
        return new(new(input.Entry.Path, "br-v1", bytes.Length, Hash(bytes)), bytes);
    }

    private static Block ChooseBlock(PilotGeneration build, Input? old, Input current, Block whole)
    {
        const int minimum = 128 * 1024;
        if (!build.HasDelta || old is null || old.Entry.Component != current.Entry.Component ||
            old.Bytes.Length is < minimum or > PilotDeltaWorker.MaxBytes ||
            current.Bytes.Length is < minimum or > PilotDeltaWorker.MaxBytes) return whole;

        byte[] patch;
        try { patch = PilotDeltaWorker.Encode(build, old.Bytes, current.Bytes); }
        catch (Exception error) when (error is InvalidDataException or IOException or TimeoutException)
        { return whole; } // No bounded frame available. Unknown process exit still aborts.
        var chunk = new PilotChunk(current.Entry.Path, "zstd-dict-v1", patch.Length, Hash(patch),
            old.Entry.Length, old.Entry.Sha256);
        if (Cost(chunk) * 100 > Cost(whole.Chunk) * 80) return whole;
        var decoded = PilotDeltaWorker.Decode(build, old.Bytes, patch, current.Bytes.Length);
        if (!decoded.AsSpan().SequenceEqual(current.Bytes)) throw new InvalidDataException("Delta round trip failed.");
        return new(chunk, patch);
    }

    private static Plan BuildPlan(string kind, string? basis, Block[] blocks)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var block in blocks) hash.AppendData(block.Bytes);
        return new(new(kind, basis, blocks.Sum(b => (long)b.Bytes.Length), Convert.ToHexStringLower(hash.GetHashAndReset()),
            blocks.Select(b => b.Chunk).ToArray()), blocks);
    }

    private static long Cost(PilotChunk entry) => entry.Length + JsonSerializer.SerializeToUtf8Bytes(entry).LongLength;
    private static long Cost(PilotBundle plan) => plan.Length + JsonSerializer.SerializeToUtf8Bytes(plan).LongLength;
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
