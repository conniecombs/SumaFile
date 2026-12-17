using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class TransferProgressRateTrackerTests
{
    private const ulong MB = 1024 * 1024;

    [Fact]
    public void Format_UsesByteDeltaToReportSpeedAndEta()
    {
        var now = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
        var tracker = new TransferProgressRateTracker(() => now);
        var context = new TransferProgressContext(false, 1, @"V:\Movies", @"R:\Movies");

        var first = tracker.Format(context, Running(0, 100 * MB));
        now = now.AddSeconds(1);
        var second = tracker.Format(context, Running(50 * MB, 100 * MB));

        Assert.Equal("Calculating speed", first.Speed);
        Assert.Equal("50 MB/s", second.Speed);
        Assert.Equal("1s remaining", second.Eta);
    }

    /// <summary>
    /// Files skipped, found already copied or moved by renaming count as done, so the percentage reaches 100,
    /// but nothing was written for them. Taken for speed, a merge that skipped most of a large tree read as
    /// gigabytes a second. The speed is measured on the bytes written.
    /// </summary>
    [Fact]
    public void Format_MeasuresTheSpeedOnTheBytesWritten()
    {
        var now = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
        var tracker = new TransferProgressRateTracker(() => now);
        var context = new TransferProgressContext(false, 1, @"V:\Movies", @"R:\Movies");

        tracker.Format(context, Running(0, 1000 * MB, written: 0));
        now = now.AddSeconds(1);
        var copying = tracker.Format(context, Running(10 * MB, 1000 * MB, written: 10 * MB));
        now = now.AddSeconds(1);
        // 500 MB of skipped files in this second, and 10 MB copied.
        var skipping = tracker.Format(context, Running(520 * MB, 1000 * MB, written: 20 * MB));

        Assert.Equal("10 MB/s", copying.Speed);
        Assert.Equal("10 MB/s", skipping.Speed);
        Assert.Equal("52%", skipping.Percent);
    }

    /// <summary>
    /// The time remaining was the bytes left over the speed. In a merge most of those bytes are skipped, which takes
    /// no time: 990 GB of a 1 TB merge already there, the rest copied at 100 MB/s, read as hours for minutes of work.
    /// It is taken from how fast the bytes done grow.
    /// </summary>
    [Fact]
    public void Format_TakesTheTimeRemainingFromHowFastTheBytesDoneGrow()
    {
        var now = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
        var tracker = new TransferProgressRateTracker(() => now);
        var context = new TransferProgressContext(false, 1, @"V:\Movies", @"R:\Movies");

        tracker.Format(context, Running(0, 10_000 * MB, written: 0));
        now = now.AddSeconds(1);
        // 2 GB done in a second, 10 MB of it written: 8 GB left at that pace is four seconds.
        var merging = tracker.Format(context, Running(2010 * MB, 10_000 * MB, written: 10 * MB));

        Assert.Equal("10 MB/s", merging.Speed);
        Assert.Equal("4s remaining", merging.Eta);
    }

    /// <summary>
    /// A transfer that stops moving (a share that does not answer, a drive spinning up) kept showing the last
    /// speed and a time remaining that never changed. The first bytes after it start a new measurement, which a
    /// measure over the whole stall would have read far too low.
    /// </summary>
    [Fact]
    public void Format_StopsShowingASpeedWhenNothingHasMovedForAWhile()
    {
        var now = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
        var tracker = new TransferProgressRateTracker(() => now);
        var context = new TransferProgressContext(false, 1, @"V:\Movies", @"R:\Movies");

        tracker.Format(context, Running(0, 100 * MB));
        now = now.AddSeconds(1);
        var moving = tracker.Format(context, Running(10 * MB, 100 * MB));
        now = now.AddSeconds(1);
        var paused = tracker.Format(context, Running(10 * MB, 100 * MB));
        now = now.AddSeconds(TransferProgressRateTracker.StallSeconds);
        var stalled = tracker.Format(context, Running(10 * MB, 100 * MB));
        now = now.AddSeconds(1);
        var resumed = tracker.Format(context, Running(20 * MB, 100 * MB));
        now = now.AddSeconds(1);
        var measured = tracker.Format(context, Running(30 * MB, 100 * MB));

        Assert.Equal("10 MB/s", moving.Speed);
        Assert.Equal("10 MB/s", paused.Speed);
        Assert.Equal("Calculating speed", stalled.Speed);
        Assert.Equal("Estimating time", stalled.Eta);
        Assert.Equal("Calculating speed", resumed.Speed);
        Assert.Equal("10 MB/s", measured.Speed);
    }

    /// <summary>
    /// A slow file's bytes arrive when a buffer is written: 4 MB every four seconds at 1 MB/s, with the window told
    /// five times a second in between. Three seconds without a change read as a stall, and the next step was then
    /// divided by the time since the stall only: the row went "Calculating speed", then a speed several times too
    /// high, and round again.
    /// </summary>
    [Fact]
    public void Format_KeepsTheSpeedOfATransferWhoseBytesComeInSteps()
    {
        var start = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
        var now = start;
        var tracker = new TransferProgressRateTracker(() => now);
        var context = new TransferProgressContext(false, 1, @"\\nas\share", @"C:\Movies");

        var speeds = new List<string>();
        for (var tick = 0; tick <= 200; tick++)
        {
            now = start.AddMilliseconds(tick * 200);
            var written = 4 * MB * (ulong)(tick / 20);
            var display = tracker.Format(context, Running(written, 1000 * MB));
            if (tick >= 40)
            {
                speeds.Add(display.Speed);
            }
        }

        Assert.All(speeds, speed => Assert.Equal("1 MB/s", speed));
    }

    /// <summary>
    /// Steps that do not divide the window: 3 MB every three seconds. The window's start then falls between two
    /// steps, and the count there is read off the line between them, which is the steps' own rate.
    /// </summary>
    [Fact]
    public void Format_KeepsTheSpeedOfStepsThatDoNotDivideTheWindow()
    {
        var flow = new Flow(@"\\nas\share", @"C:\Movies");

        var speeds = new List<string>();
        for (var tick = 0; tick <= 300; tick++)
        {
            var speed = flow.Tell(3 * MB * (ulong)(tick / 15)).Speed;
            if (tick >= 45)
            {
                speeds.Add(speed);
            }
        }

        Assert.All(speeds, speed => Assert.Equal("1 MB/s", speed));
    }

    /// <summary>
    /// The speed is the bytes of the last eight seconds over that time. A steady flow reads steady from its first
    /// second on, and before there is a second of bytes there is no speed.
    /// </summary>
    [Fact]
    public void Format_ReadsASteadyFlowSteadilyFromItsFirstSecondOn()
    {
        var flow = new Flow();

        var speeds = new List<string>();
        for (var tick = 0; tick <= 150; tick++)
        {
            // 100 MB/s, told five times a second.
            speeds.Add(flow.Tell(20 * MB * (ulong)tick).Speed);
        }

        Assert.All(speeds.Take(5), speed => Assert.Equal("Calculating speed", speed));
        Assert.All(speeds.Skip(5), speed => Assert.Equal("100 MB/s", speed));
    }

    /// <summary>
    /// The window is of time, not of updates: the same flow told every 80 ms, as fast as the service tells it,
    /// reads the same, and the samples kept do not grow with the number of updates.
    /// </summary>
    [Fact]
    public void Format_ReadsTheSameHoweverOftenTheBytesAreTold()
    {
        var flow = new Flow(tickMilliseconds: 80);

        var speeds = new List<string>();
        for (var tick = 0; tick <= 1000; tick++)
        {
            // 50 MB/s.
            speeds.Add(flow.Tell(4 * MB * (ulong)tick).Speed);
        }

        Assert.All(speeds.Skip(13), speed => Assert.Equal("50 MB/s", speed));
    }

    /// <summary>
    /// Two seconds without a byte every fifteen, as when a drive takes that long over a flush. The speed stays
    /// while nothing moves; the next bytes are measured over the window, pause included, so it falls by the
    /// pause's share of eight seconds and no further, never rises above what the drive does, and is back once
    /// the pause has left the window.
    /// </summary>
    [Fact]
    public void Format_APauseOfTwoSecondsMovesTheSpeedByItsShareOfTheWindow()
    {
        var flow = new Flow();
        ulong written = 0;
        var readings = new List<(int Tick, bool Moving, double Speed)>();
        for (var tick = 1; tick <= 450; tick++)
        {
            // Each cycle of 75 ticks: 65 with 20 MB (100 MB/s), then 10 without.
            var moving = (tick - 1) % 75 < 65;
            written += moving ? 20 * MB : 0;
            var speed = flow.Tell(written).Speed;
            if (tick >= 75)
            {
                readings.Add((tick, moving, MegabytesPerSecond(speed)));
            }
        }

        Assert.All(readings, reading => Assert.InRange(reading.Speed, 75, 100));
        // While nothing moves the last speed stays.
        Assert.All(
            readings.Where(reading => !reading.Moving && reading.Tick is > 140 and <= 150),
            reading => Assert.Equal(100, reading.Speed));
        // The first bytes after the pause: 6 of the last 8 seconds moved.
        Assert.Equal(75, readings.Single(reading => reading.Tick == 151).Speed);
        // Eight seconds on, the pause has left the window.
        Assert.Equal(100, readings.Single(reading => reading.Tick == 151 + 40).Speed);
    }

    /// <summary>
    /// While a file is being flushed its bytes wait for the drive: that is no stall. The speed stays for as long
    /// as the flush takes, and the stall's three seconds run only once no file is being flushed any more.
    /// </summary>
    [Fact]
    public void Format_KeepsTheSpeedWhileAFileIsBeingFlushed()
    {
        var flow = new Flow();
        ulong written = 0;
        for (var tick = 1; tick <= 25; tick++)
        {
            written += 2 * MB;
            flow.Tell(written);
        }

        // Ten seconds in which one of several files is being flushed and nothing is written.
        var flushing = Enumerable.Range(0, 50).Select(_ => flow.Tell(written, TransferSaving.Some)).ToList();
        Assert.All(flushing, display => Assert.Equal("10 MB/s", display.Speed));
        Assert.All(flushing, display => Assert.Equal("1m 35s remaining", display.Eta));

        // The flush is over and still nothing moves: a stall, three seconds from here.
        var waiting = Enumerable.Range(0, 13).Select(_ => flow.Tell(written)).ToList();
        Assert.All(waiting, display => Assert.Equal("10 MB/s", display.Speed));
        flow.Tell(written);
        flow.Tell(written);
        var stalled = flow.Tell(written);
        Assert.Equal("Calculating speed", stalled.Speed);
        Assert.Equal("Estimating time", stalled.Eta);
    }

    /// <summary>
    /// A task that does nothing but flush says so in place of its speed, once that has lasted a second, and keeps
    /// the time remaining it showed. The bytes that follow are measured over the window with the flush in it: the
    /// speed reads low at first, which is what the last eight seconds did, and is back eight seconds on.
    /// </summary>
    [Fact]
    public void Format_SaysSavingToDiskWhileEveryFileIsBeingFlushed()
    {
        var flow = new Flow();
        ulong written = 0;
        for (var tick = 1; tick <= 25; tick++)
        {
            written += 2 * MB;
            flow.Tell(written);
        }

        // Ten seconds of flushing. The first update that finds it, and those of the second after it, keep the speed.
        var flushing = Enumerable.Range(0, 50).Select(_ => flow.Tell(written, TransferSaving.All)).ToList();
        Assert.All(flushing.Take(5), display => Assert.Equal("10 MB/s", display.Speed));
        Assert.All(flushing.Skip(5), display => Assert.Equal("Saving to disk", display.Speed));
        Assert.All(flushing, display => Assert.Equal("1m 35s remaining", display.Eta));
        Assert.All(flushing, display => Assert.Equal("50 MB of 1000 MB", display.Summary));

        // Bytes again. The list of files still says that all are flushed (it comes after the bytes), and the row
        // shows the speed all the same: 2 MB in the 10.2 seconds since the last bytes.
        written += 2 * MB;
        var first = flow.Tell(written, TransferSaving.All);
        Assert.Equal("200.78 KB/s", first.Speed);
        for (var tick = 1; tick <= 40; tick++)
        {
            written += 2 * MB;
            var display = flow.Tell(written);
            Assert.InRange(MegabytesPerSecond(display.Speed), 0.19, 10);
        }

        Assert.Equal("10 MB/s", flow.Tell(written + (2 * MB)).Speed);
    }

    /// <summary>
    /// Short flushes, as a large file gets them while it is written: every file is being flushed at most of the
    /// updates, and bytes move between them. The row keeps its speed and never says "Saving to disk".
    /// </summary>
    [Fact]
    public void Format_KeepsTheSpeedThroughShortFlushes()
    {
        var flow = new Flow();
        ulong written = 0;
        var speeds = new List<string>();
        for (var tick = 1; tick <= 100; tick++)
        {
            // Four updates of five find bytes written; every one finds the file being flushed.
            written += tick % 5 == 0 ? 0 : 5 * MB;
            speeds.Add(flow.Tell(written, TransferSaving.All).Speed);
        }

        Assert.DoesNotContain("Saving to disk", speeds);
        Assert.DoesNotContain("Calculating speed", speeds.Skip(5));
        // Until the window is full the bytes since the start are measured, and where a flush falls shows a little.
        Assert.All(speeds.Skip(5).Take(35), speed => Assert.InRange(MegabytesPerSecond(speed), 20, 22));
        Assert.All(speeds.Skip(40), speed => Assert.Equal("20 MB/s", speed));
    }

    /// <summary>
    /// A drive so slow that every flush takes seconds: 4 MB, then four seconds of flushing, over and over. That is
    /// the pace of the transfer, not a pause in it, and the row shows its speed throughout.
    /// </summary>
    [Fact]
    public void Format_KeepsTheSpeedOfATransferThatIsFlushedInSteps()
    {
        var flow = new Flow();
        var speeds = new List<string>();
        for (var tick = 0; tick <= 200; tick++)
        {
            var speed = flow.Tell(4 * MB * (ulong)(tick / 20), TransferSaving.All).Speed;
            if (tick >= 60)
            {
                speeds.Add(speed);
            }
        }

        Assert.All(speeds, speed => Assert.Equal("1 MB/s", speed));
    }

    /// <summary>
    /// Bytes that were not told for a minute (the window was asking about failed files) and then go on: the
    /// minute is a stall although no update saw it, and the bytes after it start a new measurement.
    /// </summary>
    [Fact]
    public void Format_StartsANewMeasurementAfterATimeWithoutUpdates()
    {
        var flow = new Flow();
        ulong written = 0;
        for (var tick = 1; tick <= 15; tick++)
        {
            written += 2 * MB;
            flow.Tell(written);
        }

        flow.Wait(TimeSpan.FromSeconds(60));
        written += 2 * MB;
        Assert.Equal("Calculating speed", flow.Tell(written).Speed);
        for (var tick = 1; tick <= 4; tick++)
        {
            written += 2 * MB;
            Assert.Equal("Calculating speed", flow.Tell(written).Speed);
        }

        written += 2 * MB;
        Assert.Equal("10 MB/s", flow.Tell(written).Speed);
    }

    /// <summary>
    /// A count that goes back starts a new measurement, also in the middle of a transfer with a full window, and
    /// the speed after it is taken from the new count alone.
    /// </summary>
    [Fact]
    public void Format_MeasuresFromTheNewCountWhenTheBytesWrittenGoBack()
    {
        var flow = new Flow();
        ulong written = 0;
        for (var tick = 1; tick <= 60; tick++)
        {
            written += 20 * MB;
            flow.Tell(written);
        }

        Assert.Equal("Calculating speed", flow.Tell(0).Speed);
        var speeds = Enumerable.Range(1, 10).Select(tick => flow.Tell(2 * MB * (ulong)tick).Speed).ToList();
        Assert.All(speeds.Take(4), speed => Assert.Equal("Calculating speed", speed));
        Assert.All(speeds.Skip(4), speed => Assert.Equal("10 MB/s", speed));
    }

    /// <summary>
    /// The computer's clock is set back an hour in the middle of a transfer. The samples taken before lie in the
    /// future then and give no time to measure over: the speed is measured anew, and is there a second later.
    /// </summary>
    [Fact]
    public void Format_MeasuresAnewWhenTheClockIsSetBack()
    {
        var flow = new Flow();
        ulong written = 0;
        for (var tick = 1; tick <= 60; tick++)
        {
            written += 2 * MB;
            flow.Tell(written);
        }

        flow.Wait(TimeSpan.FromHours(-1));
        var speeds = new List<string>();
        for (var tick = 1; tick <= 10; tick++)
        {
            written += 2 * MB;
            speeds.Add(flow.Tell(written).Speed);
        }

        Assert.All(speeds.Take(5), speed => Assert.Equal("Calculating speed", speed));
        Assert.All(speeds.Skip(5), speed => Assert.Equal("10 MB/s", speed));
    }

    [Fact]
    public void SavingOf_SaysWhetherNoneSomeOrAllOfTheFilesAreBeingFlushed()
    {
        static ActiveFile File(bool saving) => new() { Path = @"D:\a.bin", Current = 1, Total = 2, Saving = saving };

        Assert.Equal(TransferSaving.None, TransferProgressRateTracker.SavingOf([]));
        Assert.Equal(TransferSaving.None, TransferProgressRateTracker.SavingOf([File(false), File(false)]));
        Assert.Equal(TransferSaving.Some, TransferProgressRateTracker.SavingOf([File(true), File(false)]));
        Assert.Equal(TransferSaving.All, TransferProgressRateTracker.SavingOf([File(true), File(true)]));
        Assert.Equal(TransferSaving.All, TransferProgressRateTracker.SavingOf([File(true)]));
    }

    /// <summary>A speed as megabytes a second: "100 MB/s" is 100, "512 KB/s" is 0.5.</summary>
    private static double MegabytesPerSecond(string speed)
    {
        var parts = speed.Split(' ');
        var value = double.Parse(parts[0], System.Globalization.CultureInfo.CurrentCulture);
        return parts[1] switch
        {
            "MB/s" => value,
            "KB/s" => value / 1024,
            "GB/s" => value * 1024,
            _ => throw new FormatException(speed),
        };
    }

    /// <summary>
    /// A copy of 1000 MB whose bytes written are told at a steady beat, five times a second unless said otherwise,
    /// as the file service tells them.
    /// </summary>
    private sealed class Flow
    {
        private readonly TransferProgressRateTracker _tracker;
        private readonly TransferProgressContext _context;
        private readonly TimeSpan _tick;
        private DateTimeOffset _now = new(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
        private bool _told;

        public Flow(string source = @"V:\Movies", string destination = @"R:\Movies", int tickMilliseconds = 200)
        {
            _tracker = new TransferProgressRateTracker(() => _now);
            _context = new TransferProgressContext(false, 1, source, destination);
            _tick = TimeSpan.FromMilliseconds(tickMilliseconds);
        }

        /// <summary>One beat later (the first update comes at once), the bytes written are told.</summary>
        public TransferProgressDisplay Tell(ulong written, TransferSaving saving = TransferSaving.None)
        {
            if (_told)
            {
                _now += _tick;
            }

            _told = true;
            return _tracker.Format(_context, Running(written, 1000 * MB), saving);
        }

        public void Wait(TimeSpan time) => _now += time;
    }

    private static ProgressUpdate Running(ulong current, ulong total, ulong? written = null) => new()
    {
        OperationType = "copy",
        Current = current,
        Total = total,
        Transferred = written ?? current,
        Status = "running",
    };

    [Fact]
    public void Format_ResetsWhenProgressMovesBackward()
    {
        var now = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
        var tracker = new TransferProgressRateTracker(() => now);
        var context = new TransferProgressContext(false, 1, @"V:\Movies", @"R:\Movies");

        tracker.Format(context, Running(90 * MB, 100 * MB));
        now = now.AddSeconds(1);
        var reset = tracker.Format(context, Running(10 * MB, 100 * MB));

        Assert.Equal("Calculating speed", reset.Speed);
        Assert.Equal("Estimating time", reset.Eta);
    }

    [Fact]
    public void Format_IgnoresUnsizedPreparingEventSoPreSkippedBytesDoNotSpikeSpeed()
    {
        var now = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
        var tracker = new TransferProgressRateTracker(() => now);
        var context = new TransferProgressContext(false, 2, @"V:\Movies", @"R:\Movies");

        var preparing = tracker.Format(context, new ProgressUpdate
        {
            OperationType = "copy",
            Current = 0,
            Total = 0,
            CurrentItem = "Preparing transfer...",
            Status = "running",
        });
        Assert.Equal("Calculating speed", preparing.Speed);

        now = now.AddSeconds(1);
        var startedWithSkips = tracker.Format(context, Running(80 * MB, 100 * MB, written: 0));
        Assert.Equal("80%", startedWithSkips.Percent);
        Assert.Equal("80 MB of 100 MB", startedWithSkips.Summary);
        Assert.Equal("Calculating speed", startedWithSkips.Speed);

        now = now.AddSeconds(1);
        var copying = tracker.Format(context, Running(90 * MB, 100 * MB, written: 10 * MB));
        Assert.Equal("90%", copying.Percent);
        Assert.Equal("90 MB of 100 MB", copying.Summary);
        Assert.Equal("10 MB/s", copying.Speed);
        Assert.Equal("1s remaining", copying.Eta);
    }
}
