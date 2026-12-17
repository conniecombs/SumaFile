using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class TransferReplaceTargetsTests
{
    [Fact]
    public void ADestinationAnsweredWithReplaceIsKnownHoweverItIsSpelled()
    {
        var targets = new TransferReplaceTargets();
        Assert.False(targets.Contains(@"C:\dest\x.txt"));

        targets.Add(@"C:\dest\x.txt");

        Assert.True(targets.Contains(@"C:\dest\x.txt"));
        Assert.True(targets.Contains(@"c:\DEST\X.TXT"));
        Assert.True(targets.Contains("C:/dest/x.txt"));
        Assert.False(targets.Contains(@"C:\dest\y.txt"));
    }

    [Fact]
    public void AFailureWithoutADestinationIsNeverAKnownTarget()
    {
        var targets = new TransferReplaceTargets();

        targets.Add("");
        targets.Add(null);

        Assert.False(targets.Contains(""));
        Assert.False(targets.Contains(null));
        Assert.False(targets.Contains("   "));
    }
}
