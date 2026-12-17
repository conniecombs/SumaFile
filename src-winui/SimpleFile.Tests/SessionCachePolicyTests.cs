using SimpleFile.Core;
using Xunit;
using static SimpleFile.Core.SessionCachePolicy;

namespace SimpleFile.Tests;

public sealed class SessionCachePolicyTests
{
    [Theory]
    [InlineData(0, 128)]
    [InlineData(2048, 64)]
    [InlineData(6144, 96)]
    [InlineData(12_288, 160)]
    [InlineData(24_576, 256)]
    [InlineData(49_152, 384)]
    [InlineData(131_072, 512)]
    public void AutoSelectsABoundedBudgetFromAvailableHardware(int memory, int expected)
    {
        Assert.Equal(expected, BudgetMiB(Auto, memory * MiB));
        Assert.Equal(expected, BudgetMiB("99999999999999", memory * MiB));
        Assert.Equal(expected, BudgetMiB(null, memory * MiB));
        Assert.Equal(64, BudgetMiB("64", memory * MiB));
    }

    [Fact]
    public void AllBudgetsRespectTheLimitAndRelievePressureWithoutChangingTheSetting()
    {
        foreach (var choice in Choices)
        {
            const long available = 16_384 * MiB;
            var full = Limits(choice, available, false);
            var pressure = Limits(choice, available, true);
            Assert.Equal(BudgetMiB(choice, available) * MiB, full.Total);
            Assert.InRange(pressure.Total, 0, Math.Min(48 * MiB, full.Total / 4));
            Assert.Equal(0, pressure.Images + pressure.Videos + pressure.Search);
            Assert.Equal(full, Limits(choice, available, false));
            if (choice == Off) Assert.Equal(default, full);
            else Assert.True(full.Service > 0 && full.Images > 0 && full.Videos > 0 && full.Icons > 0 && full.Search > 0);
        }
    }

    [Fact]
    public void AWindowsSignalOrLittleFreeRamTriggersTrimmingAndRecoveryNeedsSomeHeadroom()
    {
        const long memory = 16_384 * MiB;
        Assert.True(IsLow(true, memory, memory, false));
        Assert.True(IsLow(false, memory, 1000 * MiB, false));
        Assert.False(IsLow(false, memory, 1500 * MiB, false));
        Assert.True(IsLow(false, memory, 1500 * MiB, true));
        Assert.False(IsLow(false, memory, 2100 * MiB, true));
        Assert.False(IsLow(false, 0, 0, false));
    }
}
