using System.ComponentModel;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class StartupFailureTests
{
    private const string PrivateText = @"C:\Users\private\secret.txt";

    [Fact]
    public void MissingAndIncompatibleServicesOfferBothRepairPaths()
    {
        var missing = Describe(new FileNotFoundException(PrivateText, ServiceLocator.ExecutableName));
        var incompatible = Describe(new IpcException(Protocol.ErrHandshake, PrivateText));

        Assert.Equal(missing, Describe(new FileNotFoundException("different message", ServiceLocator.ExecutableName)));
        Assert.Equal(missing.Title, Describe(new Win32Exception(2, PrivateText)).Title);
        Assert.NotEqual(missing.Title, incompatible.Title);
        Assert.Contains("Setup", missing.Advice);
        Assert.Contains("MSI", missing.Advice);
        Assert.Contains("ZIP", missing.Advice);
        Assert.Equal(missing.Advice, incompatible.Advice);
        Assert.Contains(Protocol.ErrHandshake.ToString(), incompatible.Details);
    }

    [Fact]
    public void AccessAndTimeoutFailuresHaveDifferentRemedies()
    {
        var access = Describe(new UnauthorizedAccessException(PrivateText));
        var policy = Describe(new Win32Exception(1260, PrivateText));
        var timeout = Describe(new TimeoutException(PrivateText));
        var unknown = Describe(new IOException(PrivateText));
        Assert.Equal(access.Advice, policy.Advice);
        Assert.Contains("1260", policy.Details);
        Assert.Equal(timeout.Advice, Describe(IpcException.Transport(PrivateText, new TimeoutException())).Advice);
        Assert.Equal(3, new[] { access.Advice, timeout.Advice, unknown.Advice }.Distinct().Count());
    }

    [Fact]
    public void MissingWorkspaceFileDoesNotTriggerServiceRepair()
    {
        var missing = new FileNotFoundException(PrivateText, ServiceLocator.ExecutableName);
        var workspace = Describe(missing, serviceStarted: true);
        Assert.NotEqual(Describe(missing).Advice, workspace.Advice);
        Assert.Equal(workspace.Advice, Describe(new TimeoutException(PrivateText), serviceStarted: true).Advice);
        Assert.DoesNotContain("Setup", workspace.Advice);
        Assert.DoesNotContain("ZIP", workspace.Advice);
    }

    private static StartupFailure Describe(Exception error, bool serviceStarted = false)
    {
        var failure = StartupFailure.Describe(error, serviceStarted);
        Assert.Contains(Protocol.HostVersion, failure.Details);
        Assert.False(string.IsNullOrWhiteSpace(failure.Title));
        Assert.False(string.IsNullOrWhiteSpace(failure.Advice));
        Assert.DoesNotContain(PrivateText, failure.ToString());
        Assert.DoesNotContain("cargo", failure.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SIMPLEFILE_SERVICE_PATH", failure.ToString());
        return failure;
    }
}
