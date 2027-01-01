using SimpleFile.Core;
using Xunit;
using static SimpleFile.Tests.DeltaBlocks;

namespace SimpleFile.Tests;

public sealed class DeltaBlockPolicyTests
{
    [Fact]
    public void BothFilesMustFitTheInclusiveWorkerRange()
    {
        const int min = 128 * 1024, max = 8 * 1024 * 1024;
        Assert.True(Eligible(min, max));
        Assert.True(Eligible(max, min));
        Assert.False(Eligible(min - 1, max));
        Assert.False(Eligible(max, min - 1));
        Assert.False(Eligible(max + 1, min));
        Assert.False(Eligible(min, max + 1));
    }

    [Fact]
    public void PatchMustSaveTwentyPercentIncludingItsBaseReference()
    {
        var whole = new Block(new PilotChunk("a", "br-v1", 1000, new string('a', 64)), new byte[1000]);
        Block Patch(int size) => new(new PilotChunk("a", "zstd-dict-v1", size, new string('b', 64),
            131072, new string('c', 64)), new byte[size]);

        Assert.False(PreferPatch(whole, Patch(800)));
        // The serialized length field has three digits throughout this interval.
        var limit = (int)(whole.Cost * 80 / 100 - (Patch(800).Cost - 800));
        Assert.True(PreferPatch(whole, Patch(limit)));
        Assert.False(PreferPatch(whole, Patch(limit + 1)));
    }
}
