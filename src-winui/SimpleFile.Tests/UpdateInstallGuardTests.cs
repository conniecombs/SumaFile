using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class UpdateInstallGuardTests
{
    [Fact]
    public void NothingIsAskedWhenNoTransferIsRunningOrWaiting()
    {
        Assert.Null(UpdateInstallGuard.ConfirmText(0, 0));
        Assert.Null(UpdateInstallGuard.ConfirmText(-1, 0));
    }

    [Theory]
    [InlineData(1, 0, "1 transfer is running. ")]
    [InlineData(3, 0, "3 transfers are running. ")]
    [InlineData(0, 1, "1 transfer is waiting. ")]
    [InlineData(0, 4, "4 transfers are waiting. ")]
    [InlineData(2, 1, "2 transfers are running and 1 is waiting. ")]
    public void TheQuestionCountsRunningAndWaitingTransfers(int active, int queued, string start)
    {
        var text = UpdateInstallGuard.ConfirmText(active, queued);

        Assert.NotNull(text);
        Assert.StartsWith(start, text);
        Assert.Contains("closes SumaFile and stops them", text);
        Assert.Contains("offers to continue them", text);
    }
}
