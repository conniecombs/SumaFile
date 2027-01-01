using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferSupervisorTests
{
    [Fact]
    public void EmbeddedGenerationBindsUniqueRuntimeAndWindowFiles()
    {
        var files = BackgroundTransfers.RuntimeFiles;
        Assert.Equal(files.Count, files.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(BackgroundTransfers.Supervisor, files);
        Assert.Contains(PilotGeneration.Engine, files);
        Assert.Contains("BackgroundTransferWindow.xbf", files);
        Assert.All(files, name => Assert.Equal(name, Path.GetFileName(name)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(null)]
    public void SignOutDoesNotConfirmAStopOrConsumeTheRestartBudget(int? exitCode)
    {
        var record = Running();
        TransferSupervisor.RecordExit(record, exitCode, sessionEnding: true, now: 200);
        Assert.True(record.Retired);
        Assert.Null(record.LastExitCode);
        Assert.Equal([100L, 110L, 120L], record.Failures);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(null)]
    public void OrdinaryRetirementKeepsTheExitCodeAndBoundsCrashHistory(int? exitCode)
    {
        var record = Running();
        TransferSupervisor.RecordExit(record, exitCode, sessionEnding: false, now: 200);
        Assert.True(record.Retired);
        Assert.Equal(exitCode, record.LastExitCode);
        long[] expected = exitCode == 0 ? [100, 110, 120] : [110, 120, 200];
        Assert.Equal(expected, record.Failures);
    }

    private static PilotEndpoint Running() => new()
    {
        ProfileId = "test", Generation = "test", Pipe = "test", Token = "test",
        Session = 1, Pid = 123, Created = 1, Failures = [100, 110, 120],
    };
}
