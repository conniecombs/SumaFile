using System.Buffers.Binary;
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
        prior is >= PilotPatchSegments.Minimum and <= PilotDeltaWorker.MaxBytes &&
        target is >= PilotPatchSegments.Minimum and <= PilotDeltaWorker.MaxBytes;

    internal static bool PreferPatch(Block whole, Block patch) => patch.Cost * 100 <= whole.Cost * 80;

    internal static Block Compress(Input input)
    {
        var bytes = Brotli(input.Bytes);
        return new(new(input.Entry.Path, "br-v1", bytes.Length, Hash(bytes)), bytes);
    }

    private static byte[] Brotli(byte[] data)
    {
        using var stream = new MemoryStream();
        using (var encoder = new BrotliStream(stream, CompressionLevel.Optimal, leaveOpen: true))
            encoder.Write(data);
        return stream.ToArray();
    }

    internal static Block Encode(PilotGeneration build, Input prior, Input current)
    {
        var large = PilotPatchSegments.Eligible(prior.Bytes.Length, current.Bytes.Length);
        var patch = large ? EncodeSegments(build, prior.Bytes, current.Bytes)
                          : PilotDeltaWorker.Encode(build, prior.Bytes, current.Bytes);
        return new(new(current.Entry.Path, large ? PilotPatchSegments.Codec : "zstd-dict-v1", patch.Length, Hash(patch),
            prior.Entry.Length, prior.Entry.Sha256), patch);
    }

    private static byte[] EncodeSegments(PilotGeneration build, byte[] prior, byte[] current)
    {
        using var body = new MemoryStream();
        Span<byte> header = stackalloc byte[sizeof(int)];
        const int size = PilotPatchSegments.Size;
        for (var offset = 0; offset < current.Length; offset += size)
        {
            var bytes = current.AsSpan(offset, Math.Min(size, current.Length - offset)).ToArray();
            var count = Math.Clamp(prior.Length - offset, 0, size);
            var part = PilotPatchSegments.UsesDictionary(count, bytes.Length)
                ? PilotDeltaWorker.Encode(build, prior.AsSpan(offset, count).ToArray(), bytes)
                : Brotli(bytes);
            if (part.Length is <= 0 or > PilotPatchSegments.MaxFrame)
                throw new InvalidDataException("Oversized delta segment.");
            BinaryPrimitives.WriteInt32LittleEndian(header, part.Length);
            body.Write(header);
            body.Write(part);
        }
        return body.ToArray();
    }

    internal static void VerifyPatch(PilotGeneration build, Input prior, Input current, Block patch,
        Action<PilotWorkerUsage>? measure = null)
    {
        byte[] Decode(byte[] basis, byte[] frame, int length, CancellationToken ct) =>
            PilotDeltaWorker.Decode(build, basis, frame, length, ct, measure);
        using var source = new MemoryStream(prior.Bytes, writable: false);
        var decoded = patch.Chunk.Codec == PilotPatchSegments.Codec
            ? PilotPatchSegments.Decode(source, prior.Entry.Sha256, patch.Bytes, current.Bytes.Length, Decode, default)
            : Decode(prior.Bytes, patch.Bytes, current.Bytes.Length, default);
        if (!decoded.AsSpan().SequenceEqual(current.Bytes)) throw new InvalidDataException("Delta round trip failed.");
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
