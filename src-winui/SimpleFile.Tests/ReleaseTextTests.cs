using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ReleaseTextTests
{
    [Theory]
    [InlineData("0.8.0", "0.8.0 Public Beta")]
    [InlineData("v0.8.1", "0.8.1 Public Beta")]
    [InlineData("0.9.0-nightly.20261217.g458bb40", "0.9.0-nightly.20261217.g458bb40")]
    [InlineData("0.9.0-rc.1", "0.9.0-rc.1")]
    [InlineData("1.0.0", "1.0.0")]
    [InlineData("1.2.0", "1.2.0")]
    public void OnlyPlainZeroMajorReleasesArePublicBetas(string version, string expected)
    {
        Assert.Equal(expected, ReleaseText.DisplayVersion(version));
    }
}
