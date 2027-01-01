using System.Security.Cryptography;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    [DeltaTheory]
    [InlineData(1)]
    [InlineData(PilotDeltaWorker.MaxBytes)]
    public void ManagedTransactionDeltaWorkerRoundTripsAtPipeLimits(int size)
    {
        using var setup = new ManagedSetup();
        var basis = new byte[size];
        new Random(319).NextBytes(basis);
        var target = new byte[size];
        target[^1] = 42;
        var patch = PilotDeltaWorker.Encode(setup.Build, basis, target, setup.Ct);

        // A failed worker must leave neither partial output nor state for the next request.
        Assert.Throws<InvalidDataException>(() =>
            PilotDeltaWorker.Decode(setup.Build, basis, [.. patch, 0], size, setup.Ct));
        var restored = PilotDeltaWorker.Decode(setup.Build, basis, patch, size, setup.Ct);
        Assert.True(restored.AsSpan().SequenceEqual(target));
    }

    [DeltaTheory]
    [InlineData("checksum", false)]
    [InlineData("truncated", false)]
    [InlineData("trailing", false)]
    [InlineData("truncated", true)]
    [InlineData("trailing", true)]
    public void ManagedTransactionDeltaFallsBackFromSignedMalformedFrames(string fault, bool damageWhole)
    {
        using var setup = new ManagedSetup();
        setup.PreparePackages();
        var manifest = setup.Plans;
        DamageFrame("delta", "zstd-dict-v1");
        if (damageWhole) DamageFrame("whole", "br-v1");
        setup.Resign(manifest);

        using var result = setup.Apply();
        setup.AssertTarget(result);
        Assert.True(result.FellBack);
        Assert.Equal(damageWhole ? "full" : "whole", result.Delivery!.Kind);
        Assert.Equal(damageWhole ? 3 : 2, result.Delivery.Attempts);
        Assert.Empty(result.DecoderRuns);

        void DamageFrame(string kind, string codec)
        {
            // Re-sign matching lengths and hashes so the decoder sees the defect.
            var plan = manifest.Plans.Single(p => p.Kind == kind);
            var entry = Assert.Single(plan.Entries);
            Assert.Equal(codec, entry.Codec);
            var original = File.ReadAllBytes(Path.Combine(setup.Packages, plan.Sha256 + ".bin"));
            byte[] damaged = fault switch
            {
                "truncated" => original[..^1],
                "trailing" => [.. original, 0],
                "checksum" => [.. original.AsSpan(0, original.Length - 1), (byte)(original[^1] ^ 1)],
                _ => throw new ArgumentOutOfRangeException(nameof(fault)),
            };
            var hash = Convert.ToHexStringLower(SHA256.HashData(damaged));
            File.WriteAllBytes(Path.Combine(setup.Packages, hash + ".bin"), damaged);
            var part = entry with { Length = damaged.Length, Sha256 = hash };
            manifest.Plans[Array.IndexOf(manifest.Plans, plan)] = plan with
                { Length = damaged.Length, Sha256 = hash, Entries = [part] };
        }
    }
}
