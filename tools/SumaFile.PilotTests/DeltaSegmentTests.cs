using System.Buffers.Binary;
using System.Security.Cryptography;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [DeltaTheory]
    [InlineData("grow")]
    [InlineData("shrink")]
    [InlineData("v1")]
    [InlineData("base")]
    [InlineData("bad-frame")]
    [InlineData("zero")]
    [InlineData("oversize")]
    [InlineData("truncated")]
    [InlineData("trailing")]
    public void ManagedTransactionDeltaChecksSegmentBoundariesAndFallback(string test)
    {
        using var setup = new ManagedSetup();
        const int shortLength = PilotDeltaWorker.MaxBytes + 13;
        const int longLength = 10 * PilotPatchSegments.Size + 7;
        setup.PreparePackages(largePair: test == "shrink" ? (longLength, shortLength) : (shortLength, longLength));
        var manifest = setup.Plans;
        Assert.Equal(PilotInventory.BundleV2, manifest.Format);
        var delta = manifest.Plans.Single(p => p.Kind == "delta");
        var part = Assert.Single(delta.Entries);
        Assert.Equal(PilotPatchSegments.Codec, part.Codec);
        var old = Path.Combine(setup.Root, "generations", setup.Baseline.Digest, part.Path);
        var original = Hash(old);
        var folder = Path.Combine(setup.Root, "generations", setup.Candidate.Digest);
        if (test == "v1")
        {
            setup.Resign(manifest with { Format = PilotInventory.BundleV1 });
            Assert.Throws<InvalidDataException>(() => setup.Apply());
            Assert.False(Directory.Exists(folder));
            Assert.Equal(original, Hash(old));
            return;
        }
        if (test == "base")
        {
            delta.Entries[0] = part with { BaseSha256 = new string('0', 64) };
            setup.Resign(manifest);
        }
        else if (test is not ("grow" or "shrink"))
        {
            // Bind the damaged frame to a fresh signature and hash. A plain
            // download corruption would be rejected before reconstruction.
            var bytes = File.ReadAllBytes(Path.Combine(setup.Packages, delta.Sha256 + ".bin"));
            switch (test)
            {
                case "zero": BinaryPrimitives.WriteInt32LittleEndian(bytes, 0); break;
                case "oversize": BinaryPrimitives.WriteInt32LittleEndian(bytes, int.MaxValue); break;
                case "truncated": bytes = bytes[..^1]; break;
                case "trailing": bytes = [.. bytes, 1]; break;
                case "bad-frame": bytes[sizeof(int)] ^= 1; break;
                default: throw new ArgumentOutOfRangeException(nameof(test));
            }
            var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
            File.WriteAllBytes(Path.Combine(setup.Packages, digest + ".bin"), bytes);
            manifest.Plans[Array.IndexOf(manifest.Plans, delta)] = delta with
            {
                Sha256 = digest, Length = bytes.Length, Entries = [part with { Sha256 = digest, Length = bytes.Length }],
            };
            setup.Resign(manifest);
        }
        using var result = setup.Apply();
        setup.AssertTarget(result);
        Assert.Equal(original, Hash(old));
        var fallback = test is not ("grow" or "shrink");
        Assert.Equal(fallback, result.FellBack);
        Assert.Equal(fallback ? "whole" : "delta", result.Delivery!.Kind);
        Assert.Equal(fallback ? 2 : 1, result.Delivery.Attempts);
        Assert.Equal(fallback ? 0 : 8, result.DecoderRuns.Count);
        Assert.Equal(fallback, result.Delivery.RequestedBytes > result.Delivery.EstimatedBytes);
    }
}
