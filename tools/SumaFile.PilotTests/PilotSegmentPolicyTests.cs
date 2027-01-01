using System.Buffers.Binary;
using System.Security.Cryptography;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class PilotSegmentPolicyTests
{
    private const int Target = 9 * PilotPatchSegments.Size;

    // A fake decoder lets these tests count calls independently of the
    // real worker's handling of a malformed or cancelled frame.
    private static byte[] Frames()
    {
        var frames = new byte[9 * 5];
        for (var i = 0; i < frames.Length; i += 5)
            BinaryPrimitives.WriteInt32LittleEndian(frames.AsSpan(i), 1);
        return frames;
    }

    [Fact]
    public void OriginalWorkerLimitAndTotalOutputBudgetDoNotChange()
    {
        const int old = 8 << 20;
        Assert.Equal(old, PilotDeltaWorker.MaxBytes);
        Assert.Equal(5 * old, PilotInventory.MaxBundleOutput);
        Assert.False(PilotPatchSegments.Eligible(old, Target));
        Assert.False(PilotPatchSegments.Eligible(Target, old));
        Assert.True(PilotPatchSegments.Eligible(old + 1, 32 << 20));
        Assert.False(PilotPatchSegments.Eligible(1L + (32 << 20), Target));
        Assert.False(PilotPatchSegments.Eligible(Target, long.MaxValue));
    }

    [Fact]
    public void FramingOfTheLastSegmentIsCheckedBeforeAnyDecoderStarts()
    {
        using var basis = new MemoryStream(new byte[Target]);
        var frames = Frames();
        foreach (var n in new[] { int.MinValue, -1, 0, 2, int.MaxValue })
        {
            BinaryPrimitives.WriteInt32LittleEndian(frames.AsSpan(frames.Length - 5), n);
            Assert.Throws<InvalidDataException>(() => PilotPatchSegments.Decode(basis, "", frames, Target,
                (_, _, _, _) => throw new InvalidOperationException("Unexpected decoder."), default));
            Assert.Equal(0, basis.Position);
        }
    }

    [Fact]
    public void CancellationDuringOneSegmentPreventsTheNext()
    {
        using var basis = new MemoryStream(new byte[Target]);
        using var cancel = new CancellationTokenSource();
        int calls = 0;
        Assert.ThrowsAny<OperationCanceledException>(() =>
            PilotPatchSegments.Decode(basis, "", Frames(), Target, (prior, _, _, _) =>
            {
                calls++;
                cancel.Cancel();
                return prior;
            }, cancel.Token));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ShorteningAFileStillChecksTheUnusedSuffix()
    {
        var data = new byte[Target + 1];
        var digest = Convert.ToHexStringLower(SHA256.HashData(data));
        using var basis = new MemoryStream(data);
        data[^1]++;
        Assert.Throws<InvalidDataException>(() =>
            PilotPatchSegments.Decode(basis, digest, Frames(), Target, (prior, _, _, _) => prior, default));
        Assert.Equal(data.Length, basis.Position);
    }
}
