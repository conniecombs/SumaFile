using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace SimpleFile.Core;

// The v2 fixture binds one complete base and one complete target. There are
// no embedded paths, offsets or output sizes. Each successive 1 MiB range
// has a little-endian encoded length followed by exactly that many bytes.
// A short or missing dictionary at the end uses a complete Brotli range.
internal static class PilotPatchSegments
{
    internal const string Codec = "zstd-blocks-v1";
    internal const int Size = 1 << 20;
    internal const int MaxFile = 32 * Size;
    internal const int MaxFrame = Size + 65536;
    internal const int Minimum = 128 * 1024;

    internal static bool Eligible(long prior, long target) =>
        prior is > PilotDeltaWorker.MaxBytes and <= MaxFile &&
        target is > PilotDeltaWorker.MaxBytes and <= MaxFile;

    internal static bool UsesDictionary(int prior, int target) => prior >= Minimum && target >= Minimum;

    internal delegate byte[] Decoder(byte[] basis, byte[] patch, int length, CancellationToken ct);

    private static int NextLength(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < sizeof(int)) throw Invalid();
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (length is <= 0 or > MaxFrame || length > bytes.Length - sizeof(int)) throw Invalid();
        return length;
    }

    private static void CheckFrames(ReadOnlySpan<byte> payload, int length)
    {
        // Check the complete framing before starting even one decoder.
        for (var offset = 0; offset < length; offset += Size)
            payload = payload[(sizeof(int) + NextLength(payload))..];
        if (!payload.IsEmpty) throw Invalid();
    }

    internal static byte[] Decode(Stream basis, string expectedDigest, ReadOnlySpan<byte> payload,
        int length, Decoder decode, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var basisLength = basis.Length;
        if (!Eligible(basisLength, length)) throw Invalid();
        CheckFrames(payload, length);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var output = new byte[length];
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            basis.Position = 0;
            for (var offset = 0; offset < length; offset += Size)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var frame = payload.Slice(sizeof(int), NextLength(payload));
                payload = payload[(sizeof(int) + frame.Length)..];
                var count = Math.Min(Size, length - offset);
                var prior = ReadBasis(basis, basisLength, hash);
                if (UsesDictionary(prior.Length, count))
                {
                    var restored = decode(prior, frame.ToArray(), count, deadline.Token);
                    if (restored.Length != count) throw Invalid();
                    restored.CopyTo(output, offset);
                }
                else
                    Expand(frame, output.AsSpan(offset, count));
            }
            // A shorter target must still authenticate the unused base suffix.
            while (basis.Position < basisLength)
            {
                deadline.Token.ThrowIfCancellationRequested();
                ReadBasis(basis, basisLength, hash);
            }
            if (basis.Length != basisLength || Convert.ToHexStringLower(hash.GetHashAndReset()) != expectedDigest)
                throw Invalid();
            deadline.Token.ThrowIfCancellationRequested();
            return output;
        }
        catch (OperationCanceledException error) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            throw new TimeoutException("Segmented patch exceeded the file deadline.", error);
        }
    }

    private static byte[] ReadBasis(Stream basis, long length, IncrementalHash hash)
    {
        var bytes = new byte[checked((int)Math.Min(Size, length - basis.Position))];
        basis.ReadExactly(bytes);
        hash.AppendData(bytes);
        return bytes;
    }

    internal static void Expand(ReadOnlySpan<byte> compressed, Span<byte> output)
    {
        using var decoder = new BrotliDecoder();
        if (decoder.Decompress(compressed, output, out var consumed, out var written) != OperationStatus.Done ||
            consumed != compressed.Length || written != output.Length) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("The patch or its original file is inconsistent.");
}
