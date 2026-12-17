using System.Text;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class StartupLogTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("sf-startup-").FullName;
    private string Log => Path.Combine(_directory, "startup.log");
    public void Dispose() => Directory.Delete(_directory, true);

    [Fact]
    public void RotatesBeforeAnEntryWouldExceedTheLimitAndKeepsTheWholeError()
    {
        var initial = new string('x', (int)StartupLog.MaxBytes - 5);
        File.WriteAllText(Log, initial);
        File.WriteAllText(Log + ".1", "older");
        StartupLog.Record("Load", new IOException("Drive unavailable · Ω"), _directory);
        Assert.Equal(initial, File.ReadAllText(Log + ".1"));
        var saved = File.ReadAllText(Log);
        Assert.Contains("Load", saved);
        Assert.Contains("Drive unavailable · Ω", saved);
        Assert.EndsWith(Environment.NewLine, saved);
    }

    [Fact]
    public void SimultaneousReportsRemainSeparate()
    {
        Parallel.For(0, 60, i => StartupLog.Record($"Item-{i:D2}", null, _directory));
        var lines = File.ReadAllLines(Log);
        Assert.Equal(60, lines.Length);
        for (var i = 0; i < 60; i++) Assert.Single(lines, line => line.EndsWith($"Item-{i:D2}", StringComparison.Ordinal));
    }

    [Fact]
    public void LockedOrInvalidLogStorageCannotInterruptStartup()
    {
        File.WriteAllText(Log, "old entry");
        using (File.Open(Log, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            StartupLog.Record("Locked", null, _directory);
            Assert.Empty(StartupLog.Tail(Log));
        }
        StartupLog.Record("Invalid directory", null, Log);
        Assert.Equal("old entry", File.ReadAllText(Log));
        StartupLog.Record("Error formatting", new Unprintable(), _directory);
        StartupLog.Record("Still working", null, _directory);
        Assert.Contains("Still working", StartupLog.Tail(Log));
    }

    private sealed class Unprintable : Exception
    {
        public override string ToString() => throw new InvalidOperationException();
    }

    [Fact]
    public void AFailedRotationKeepsBothTheCurrentLogAndAnOccupiedBackupPath()
    {
        File.WriteAllText(Log, new string('y', (int)StartupLog.MaxBytes));
        Directory.CreateDirectory(Log + ".1");
        StartupLog.Record("Cannot rotate", null, _directory);
        Assert.Equal(StartupLog.MaxBytes, new FileInfo(Log).Length);
        Assert.True(Directory.Exists(Log + ".1"));
    }

    [Fact]
    public void VeryLongEntriesAreBoundedAndAnIncompleteFirstLineIsExcluded()
    {
        StartupLog.Record(new string('Ω', (int)StartupLog.MaxBytes), null, _directory);
        Assert.Contains("[truncated]", StartupLog.Tail(Log));
        Assert.True(new FileInfo(Log).Length <= StartupLog.MaxBytes);
        File.WriteAllText(Log, new string('x', 300000) + " partial tail\r\nUseful line", Encoding.UTF8);
        Assert.Equal("Useful line", StartupLog.Tail(Log));
        Assert.Empty(StartupLog.Tail(Path.Combine(_directory, "missing")));
    }
}
