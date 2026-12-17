using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>How many of the files a task is copying are being flushed to the drive.</summary>
public enum TransferSaving
{
    /// <summary>None of them, or no file is being copied.</summary>
    None,

    /// <summary>Some of them; the others are being written.</summary>
    Some,

    /// <summary>Every one of them.</summary>
    All,
}

public sealed class TransferProgressRateTracker
{
    /// <summary>
    /// Seconds without a transferred byte after which no speed is shown, or more when bytes usually come further
    /// apart (see <see cref="MovingRate"/>). The time a file is being flushed does not count.
    /// </summary>
    public const double StallSeconds = 3;

    /// <summary>The speed is the bytes of the last this many seconds over that time.</summary>
    public const double WindowSeconds = 8;

    /// <summary>Seconds of bytes a measurement needs before it gives a speed.</summary>
    public const double MinimumSeconds = 1;

    /// <summary>
    /// Seconds for which every update must have found every file being copied flushed, and no byte transferred,
    /// before the row says "Saving to disk" in place of the speed; more when bytes usually come further apart.
    /// A file's own line in Details says so after as many seconds of its own. A large file is flushed a step at
    /// a time while it is written, many times a second on a drive slower than the source: bytes move between
    /// those flushes, and the row keeps its speed.
    /// </summary>
    public const double SavingSeconds = 1;

    private readonly Func<DateTimeOffset> _now;
    private readonly MovingRate _transferred = new();
    private readonly MovingRate _done = new();
    private DateTimeOffset _startedAt;
    // Since when the task has been paused, while it is.
    private DateTimeOffset? _pausedAt;
    // Since when the task has done nothing but flush: every file being copied flushed, and no byte transferred.
    private DateTimeOffset? _onlySavingSince;

    public TransferProgressRateTracker(Func<DateTimeOffset>? now = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow);
        Reset();
    }

    public void Reset()
    {
        _startedAt = _now();
        _pausedAt = null;
        _onlySavingSince = null;
        _transferred.Reset();
        _done.Reset();
    }

    /// <summary>What the files in progress of a tuning update say about being flushed.</summary>
    public static TransferSaving SavingOf(IReadOnlyCollection<ActiveFile> files)
    {
        var saving = files.Count(file => file.Saving);
        return saving == 0 ? TransferSaving.None
            : saving == files.Count ? TransferSaving.All
            : TransferSaving.Some;
    }

    /// <param name="saving">
    /// What the task's files in progress said last about being flushed. Bytes that stand still while a file is
    /// flushed are no stall, and the speed stays.
    /// </param>
    public TransferProgressDisplay Format(
        TransferProgressContext context,
        ProgressUpdate update,
        TransferSaving saving = TransferSaving.None)
    {
        var (speed, progress, onlySaving) = Track(update, saving);
        return TransferProgressFormatter.Format(
            context,
            update,
            speed,
            AverageFilesPerSecond(update),
            progress,
            onlySaving);
    }

    /// <summary>
    /// The speed, measured on the bytes written (a skipped file or one renamed in place moves the bytes done but
    /// writes nothing), and the rate the bytes done grow at, which the time remaining is taken from: the bytes left
    /// to do include those that will be skipped or renamed, which take no time. And whether the task does nothing
    /// but flush files now, which the row says in place of the speed.
    /// </summary>
    private (double? Speed, double? Progress, bool OnlySaving) Track(ProgressUpdate update, TransferSaving saving)
    {
        // Paused by the user, or waiting for a drive that dropped out: nothing moves, and that is not measured.
        if (update.Status is "paused" or "waiting")
        {
            _pausedAt ??= _now();
            _onlySavingSince = null;
            return (null, null, false);
        }

        if (_pausedAt is { } pausedAt && update.Status is "running" or "finalizing")
        {
            // The task goes on. The time it stood still is no part of its speed, nor of its average of files a
            // second; the first bytes after it start a new measurement.
            _startedAt += _now() - pausedAt;
            _pausedAt = null;
            _transferred.Reset();
            _done.Reset();
        }

        if (update.Status != "running")
        {
            _onlySavingSince = null;
            return (_transferred.Rate, _done.Rate, false);
        }

        if (!_transferred.HasSample && update.Current == 0 && update.Total == 0)
        {
            return (_transferred.Rate, _done.Rate, false);
        }

        var now = _now();
        var flushing = saving != TransferSaving.None;
        var speed = _transferred.Track(update.Transferred, now, flushing);
        var progress = _done.Track(update.Current, now, flushing);
        if (saving != TransferSaving.All || _transferred.Changed)
        {
            _onlySavingSince = null;
        }
        else
        {
            _onlySavingSince ??= now;
        }

        var onlySaving = _onlySavingSince is { } since
            && (now - since).TotalSeconds >= _transferred.Wait(SavingSeconds);
        return (speed, progress, onlySaving);
    }

    private double? AverageFilesPerSecond(ProgressUpdate update)
    {
        if (update.CurrentFiles == 0)
        {
            return null;
        }

        var elapsed = (_now() - _startedAt).TotalSeconds;
        return elapsed > 0.25 ? update.CurrentFiles / elapsed : null;
    }

    /// <summary>
    /// How fast a count of bytes grows: what it gained over the last <see cref="WindowSeconds"/>, by that time.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The rate is taken when the count changes, between that change and the count as it was a window earlier, and
    /// kept until the next change. A count can grow in steps (a slow file's bytes reach the window when a buffer is
    /// written, seconds apart), and measured from change to change the steps read as one steady rate. A pause
    /// shorter than a stall is part of the time the next change is measured over: the rate then falls by what the
    /// pause cost and comes back as the pause leaves the window. Before there are <see cref="MinimumSeconds"/> of
    /// changes there is no rate.
    /// </para>
    /// <para>
    /// A count that has not changed is taken for stalled, and the rate hidden, only after
    /// <see cref="StallSeconds"/> and after two and a half of the usual gaps between its changes. Time in which a
    /// file is being flushed is not counted toward that: the bytes wait for the drive, and the rate stays. After a
    /// stall the first change only starts a new measurement: measured over the stall, it would read far too low.
    /// </para>
    /// </remarks>
    private sealed class MovingRate
    {
        // Changes that follow each other faster than this are kept as one, so that the window holds a few dozen
        // samples however often the count is told.
        private const double SampleSeconds = 0.25;

        // The count at its changes, oldest first: those of the window, and one from before the window began.
        private readonly List<(DateTimeOffset At, ulong Bytes)> _samples = [];
        private ulong _bytes;
        private DateTimeOffset _changedAt;
        private DateTimeOffset _seenAt;
        // Seconds since the last change, those spent flushing left out.
        private double _idle;
        private double? _gap;

        public double? Rate { get; private set; }

        public bool HasSample { get; private set; }

        /// <summary>Whether the count told last was another than the one before it.</summary>
        public bool Changed { get; private set; }

        public void Reset()
        {
            _samples.Clear();
            _bytes = 0;
            _changedAt = default;
            _seenAt = default;
            _idle = 0;
            _gap = null;
            Rate = null;
            HasSample = false;
            Changed = false;
        }

        /// <summary>
        /// How long the count must stand still before that is taken for more than the gap between two of its
        /// changes: <paramref name="seconds"/>, or two and a half of the usual gaps when that is longer.
        /// </summary>
        public double Wait(double seconds) => Math.Max(seconds, 2.5 * (_gap ?? 0));

        /// <param name="saving">A file is being flushed: the time since the count was last told is no idle time.</param>
        public double? Track(ulong bytes, DateTimeOffset now, bool saving)
        {
            Changed = !HasSample || bytes != _bytes;
            if (!HasSample || bytes < _bytes || now < _seenAt)
            {
                // The first sample, a count that went back (a new pass), or a clock that was set back, which
                // leaves no time to measure over: measured from here.
                HasSample = true;
                _bytes = bytes;
                _changedAt = now;
                _seenAt = now;
                _idle = 0;
                StartAt(now, bytes);
                return Rate;
            }

            if (!saving)
            {
                _idle += Math.Max(0, (now - _seenAt).TotalSeconds);
            }

            _seenAt = now;
            // Judged at a change as well: a count that was not told for the length of a stall has stalled all the
            // same, and its change starts a new measurement.
            var stalled = _idle >= Wait(StallSeconds);
            if (!Changed)
            {
                if (stalled)
                {
                    Rate = null;
                    _samples.Clear();
                }

                return Rate;
            }

            var gap = (now - _changedAt).TotalSeconds;
            _gap = _gap is { } usual ? (usual * 0.7) + (gap * 0.3) : gap;
            _bytes = bytes;
            _changedAt = now;
            _idle = 0;
            if (stalled || _samples.Count == 0)
            {
                StartAt(now, bytes);
                return Rate;
            }

            Add(now, bytes);
            Rate = Measure() ?? Rate;
            return Rate;
        }

        private void StartAt(DateTimeOffset at, ulong bytes)
        {
            Rate = null;
            _samples.Clear();
            _samples.Add((at, bytes));
        }

        private void Add(DateTimeOffset at, ulong bytes)
        {
            if (_samples.Count >= 2 && (at - _samples[^2].At).TotalSeconds < SampleSeconds)
            {
                _samples[^1] = (at, bytes);
            }
            else
            {
                _samples.Add((at, bytes));
            }

            // One sample from before the window stays: the count at the window's start lies between it and the next.
            var from = at.AddSeconds(-WindowSeconds);
            while (_samples.Count > 2 && _samples[1].At <= from)
            {
                _samples.RemoveAt(0);
            }
        }

        private double? Measure()
        {
            if (_samples.Count < 2)
            {
                return null;
            }

            var oldest = _samples[0];
            var newest = _samples[^1];
            var seconds = (newest.At - oldest.At).TotalSeconds;
            double from = oldest.Bytes;
            if (seconds > WindowSeconds)
            {
                // The window began between the two oldest samples. The count at that moment is read off the line
                // between them: for a count that grows in steps, that is the steps' own rate.
                var next = _samples[1];
                var share = (seconds - WindowSeconds) / (next.At - oldest.At).TotalSeconds;
                from += (next.Bytes - oldest.Bytes) * share;
                seconds = WindowSeconds;
            }

            return seconds >= MinimumSeconds ? (newest.Bytes - from) / seconds : null;
        }
    }
}
