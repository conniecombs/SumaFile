using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;

namespace SimpleFile.Tests;

// Keep the fixture packager and offline file measurements on one codec policy.
internal static class DeltaBlocks
{
    internal sealed record Input(PilotInventoryEntry Entry, byte[] Bytes);
    internal sealed record Block(PilotChunk Chunk, byte[] Bytes)
    {
        internal long Cost => Bytes.LongLength + JsonSerializer.SerializeToUtf8Bytes(Chunk).LongLength;
    }

    internal static bool Eligible(long prior, long target) =>
        prior is >= 128 * 1024 and <= PilotDeltaWorker.MaxBytes &&
        target is >= 128 * 1024 and <= PilotDeltaWorker.MaxBytes;

    internal static bool PreferPatch(Block whole, Block patch) => patch.Cost * 100 <= whole.Cost * 80;

    internal static Block Compress(Input input)
    {
        using var stream = new MemoryStream();
        using (var encoder = new BrotliStream(stream, CompressionLevel.Optimal, leaveOpen: true))
            encoder.Write(input.Bytes);
        var bytes = stream.ToArray();
        return new(new(input.Entry.Path, "br-v1", bytes.Length, Hash(bytes)), bytes);
    }

    internal static Block Encode(PilotGeneration build, Input prior, Input current)
    {
        var patch = PilotDeltaWorker.Encode(build, prior.Bytes, current.Bytes);
        return new(new(current.Entry.Path, "zstd-dict-v1", patch.Length, Hash(patch),
            prior.Entry.Length, prior.Entry.Sha256), patch);
    }

    internal static void VerifyPatch(PilotGeneration build, Input prior, Input current, Block patch,
        Action<PilotWorkerUsage>? measure = null)
    {
        var decoded = PilotDeltaWorker.Decode(build, prior.Bytes, patch.Bytes, current.Bytes.Length, measure: measure);
        if (!decoded.AsSpan().SequenceEqual(current.Bytes)) throw new InvalidDataException("Delta round trip failed.");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
