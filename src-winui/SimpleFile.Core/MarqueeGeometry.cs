namespace SimpleFile.Core;

// The rules of a drag-select (marquee) that can scroll. The rows a marquee touches are worked out from where rows
// lie in the list, not from the rows on screen: a list keeps only the rows on screen as controls, and a row that has
// scrolled out of view must stay selected. Rows are named by index, and a selection is kept as runs of indexes, so
// a marquee over ten thousand rows is one run.

/// <summary>A run of rows: <see cref="Length"/> rows from <see cref="Start"/>.</summary>
public readonly record struct IndexRange(int Start, int Length)
{
    public int End => Start + Length;
}

/// <summary>A set of row indexes, kept as sorted runs that neither touch nor overlap.</summary>
public sealed class IndexRanges : IEquatable<IndexRanges>
{
    public static readonly IndexRanges Empty = new([]);

    private readonly IndexRange[] _runs;

    private IndexRanges(IndexRange[] runs) => _runs = runs;

    public IReadOnlyList<IndexRange> Runs => _runs;

    public int Count => _runs.Sum(run => run.Length);

    public static IndexRanges Of(params (int Start, int Length)[] runs) =>
        FromRuns(runs.Select(run => new IndexRange(run.Start, run.Length)));

    public static IndexRanges FromIndexes(IEnumerable<int> indexes) =>
        FromRuns(indexes.Select(index => new IndexRange(index, 1)));

    public static IndexRanges FromRuns(IEnumerable<IndexRange> runs)
    {
        var merged = new List<IndexRange>();
        foreach (var run in runs.Where(run => run.Length > 0).OrderBy(run => run.Start))
        {
            if (merged.Count > 0 && run.Start <= merged[^1].End)
            {
                var last = merged[^1];
                merged[^1] = new IndexRange(last.Start, Math.Max(last.End, run.End) - last.Start);
            }
            else
            {
                merged.Add(run);
            }
        }

        return merged.Count == 0 ? Empty : new IndexRanges([.. merged]);
    }

    public bool Contains(int index)
    {
        var (low, high) = (0, _runs.Length - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (index < _runs[middle].Start)
            {
                high = middle - 1;
            }
            else if (index >= _runs[middle].End)
            {
                low = middle + 1;
            }
            else
            {
                return true;
            }
        }

        return false;
    }

    public IndexRanges Union(IndexRanges other) => FromRuns(_runs.Concat(other._runs));

    /// <summary>The rows of this set that are not in <paramref name="other"/>.</summary>
    public IndexRanges Except(IndexRanges other)
    {
        if (_runs.Length == 0 || other._runs.Length == 0)
        {
            return this;
        }

        var kept = new List<IndexRange>();
        var next = 0;
        foreach (var run in _runs)
        {
            var from = run.Start;
            while (next < other._runs.Length && other._runs[next].End <= from)
            {
                next++;
            }

            for (var cut = next; cut < other._runs.Length && other._runs[cut].Start < run.End; cut++)
            {
                if (other._runs[cut].Start > from)
                {
                    kept.Add(new IndexRange(from, other._runs[cut].Start - from));
                }

                from = Math.Max(from, other._runs[cut].End);
            }

            if (from < run.End)
            {
                kept.Add(new IndexRange(from, run.End - from));
            }
        }

        return kept.Count == 0 ? Empty : new IndexRanges([.. kept]);
    }

    /// <summary>The rows that are in one of the two sets and not in the other.</summary>
    public IndexRanges SymmetricExcept(IndexRanges other) => Except(other).Union(other.Except(this));

    public bool Equals(IndexRanges? other) => other is not null && _runs.AsSpan().SequenceEqual(other._runs);

    public override bool Equals(object? obj) => Equals(obj as IndexRanges);

    public override int GetHashCode() => _runs.Aggregate(_runs.Length, (hash, run) => HashCode.Combine(hash, run.Start, run.Length));

    public override string ToString() => string.Join(" ", _runs.Select(run => $"{run.Start}+{run.Length}"));
}

/// <summary>A row that is on screen: its index and its bounds, in whatever space the caller measures in.</summary>
public readonly record struct MarqueeSample(int Index, double X, double Y, double Width, double Height);

/// <summary>
/// Where a list's rows lie, in the list's own space: row 0 has its top left corner at (0, 0), and scrolling moves
/// nothing. Rows fill lines of <see cref="Columns"/> from left to right; a Details or List view has one column. A
/// row is <see cref="ItemWidth"/> by <see cref="ItemHeight"/>, and the next one starts a pitch on.
/// </summary>
public sealed record MarqueeLayout(int Count, int Columns, double PitchX, double PitchY, double ItemWidth, double ItemHeight)
{
    /// <summary>
    /// The layout of a list of <paramref name="count"/> rows, read from the rows that are on screen. Every view has
    /// rows of one size at an even pitch, so a few of them tell where all the others are. Null when nothing is on
    /// screen to read it from.
    /// </summary>
    /// <remarks>
    /// One line of tiles on screen says neither how far apart the lines are nor, alone, how many tiles a line
    /// holds: <paramref name="pitchX"/>, <paramref name="pitchY"/> and <paramref name="columns"/> are what the
    /// list's panel says about that, used where the rows on screen cannot tell.
    /// </remarks>
    public static MarqueeLayout? FromSamples(
        int count,
        IReadOnlyList<MarqueeSample> samples,
        double? pitchX = null,
        double? pitchY = null,
        int? columns = null)
    {
        if (count <= 0 || samples.Count == 0)
        {
            return null;
        }

        var ordered = samples.OrderBy(sample => sample.Index).ToArray();
        var first = ordered[0];
        if (first.Width <= 0 || first.Height <= 0)
        {
            return null;
        }

        // A row that is not to the right of the one before it starts a new line.
        var lineStarts = new List<MarqueeSample>();
        MarqueeSample? besideFirst = null;
        for (var index = 1; index < ordered.Length; index++)
        {
            if (ordered[index].Index != ordered[index - 1].Index + 1)
            {
                continue;
            }

            if (ordered[index].X <= ordered[index - 1].X)
            {
                lineStarts.Add(ordered[index]);
            }
            else if (besideFirst is null && ordered[index - 1].Index == first.Index)
            {
                besideFirst = ordered[index];
            }
        }

        int perLine;
        if (lineStarts.Count >= 2)
        {
            perLine = lineStarts[1].Index - lineStarts[0].Index;
        }
        else if (lineStarts.Count == 1)
        {
            // The rows on screen start with a whole line: the first of them is the line's first row.
            perLine = lineStarts[0].Index - first.Index;
        }
        else
        {
            // No second line on screen: the folder fits on one line, or one line of a longer folder is all that
            // shows, and then that line is as long as lines are.
            perLine = columns ?? (ordered.Length == count ? count : ordered.Length);
        }

        perLine = Math.Clamp(perLine, 1, count);
        var acrossPitch = besideFirst is { } beside ? beside.X - first.X : pitchX ?? first.Width;
        var downPitch = lineStarts.Count > 0
            ? (lineStarts[0].Y - first.Y) / Math.Max(1, (lineStarts[0].Index - first.Index + perLine - 1) / perLine)
            : pitchY ?? first.Height;
        return acrossPitch > 0 && downPitch > 0
            ? new MarqueeLayout(count, perLine, acrossPitch, downPitch, first.Width, first.Height)
            : null;
    }

    /// <summary>
    /// Whether the rows on screen are where this layout says they are, relative to each other. They are not after
    /// the pane was resized in a Tiles view, which changes how many tiles a line holds.
    /// </summary>
    public bool Fits(IReadOnlyList<MarqueeSample> samples)
    {
        if (samples.Count == 0)
        {
            return true;
        }

        var (originX, originY) = Origin(samples[0]);
        foreach (var sample in samples)
        {
            var (x, y) = Origin(sample);
            if (sample.Index >= Count || Math.Abs(x - originX) > 1 || Math.Abs(y - originY) > 1)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Where row 0's top left corner is, in the space <paramref name="sample"/> was measured in.</summary>
    public (double X, double Y) Origin(MarqueeSample sample) =>
        (sample.X - sample.Index % Columns * PitchX, sample.Y - sample.Index / Columns * PitchY);

    /// <summary>
    /// The rows the rectangle touches, on screen or not. The rectangle is in the list's own space. A row whose edge
    /// the rectangle only reaches is touched; the gap between two tiles is not a tile.
    /// </summary>
    public IndexRanges Touched(double x, double y, double width, double height)
    {
        var lines = (Count + Columns - 1) / Columns;
        var firstLine = Math.Max(0, (int)Math.Ceiling((y - ItemHeight) / PitchY));
        var lastLine = Math.Min(lines - 1, (int)Math.Floor((y + height) / PitchY));
        var firstColumn = Math.Max(0, (int)Math.Ceiling((x - ItemWidth) / PitchX));
        var lastColumn = Math.Min(Columns - 1, (int)Math.Floor((x + width) / PitchX));
        if (firstLine > lastLine || firstColumn > lastColumn)
        {
            return IndexRanges.Empty;
        }

        if (firstColumn == 0 && lastColumn == Columns - 1)
        {
            var start = firstLine * Columns;
            return IndexRanges.Of((start, Math.Min(Count, (lastLine + 1) * Columns) - start));
        }

        var runs = new List<IndexRange>(lastLine - firstLine + 1);
        for (var line = firstLine; line <= lastLine; line++)
        {
            var start = line * Columns + firstColumn;
            runs.Add(new IndexRange(start, Math.Min(Count, line * Columns + lastColumn + 1) - start));
        }

        return IndexRanges.FromRuns(runs);
    }
}

/// <summary>Scrolling a list while a marquee is dragged in it.</summary>
public static class MarqueeScroll
{
    /// <summary>How near to the top or bottom edge of the pane the pointer starts the list scrolling.</summary>
    public const double EdgeBand = 24;

    /// <summary>The slowest and the fastest the list scrolls by itself, in pixels a second.</summary>
    public const double MinSpeed = 60;

    public const double MaxSpeed = 6000;

    /// <summary>Pixels a second added for each pixel the pointer is further into the band, or past the edge.</summary>
    private const double Gain = 10;

    /// <summary>The longest stretch of time one step stands for, so that a pause does not become a jump.</summary>
    private const double LongestStep = 0.1;

    private const double RowsPerNotch = 3;

    private const double WheelNotch = 120;

    /// <summary>
    /// How fast the list scrolls with the pointer at <paramref name="pointerY"/> in a pane
    /// <paramref name="viewportHeight"/> high: nothing while it is well inside, slowly once it is within the band at
    /// an edge, and faster the further it goes, past the edge too. Negative is up.
    /// </summary>
    public static double Speed(double pointerY, double viewportHeight)
    {
        if (viewportHeight < 2 * EdgeBand)
        {
            return 0;
        }

        var above = EdgeBand - pointerY;
        var below = pointerY - (viewportHeight - EdgeBand);
        if (above > 0)
        {
            return -Math.Min(MaxSpeed, MinSpeed + above * Gain);
        }

        return below > 0 ? Math.Min(MaxSpeed, MinSpeed + below * Gain) : 0;
    }

    /// <summary>How far the list scrolls in the <paramref name="seconds"/> since the step before.</summary>
    public static double Step(double pointerY, double viewportHeight, double seconds) =>
        Speed(pointerY, viewportHeight) * Math.Clamp(seconds, 0, LongestStep);

    /// <summary>How far one turn of the wheel scrolls: three rows a notch, down when turned towards the user.</summary>
    public static double WheelStep(int wheelDelta, double rowPitch) => -wheelDelta / WheelNotch * RowsPerNotch * rowPitch;
}

/// <summary>Where a line of text sits in a block wider than it.</summary>
public enum TextSide
{
    Left,
    Center,
    Right,
}

/// <summary>A box in a row: its top left corner, its width and its height.</summary>
public readonly record struct MarqueeBox(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;

    public double Bottom => Y + Height;
}

/// <summary>When a press on a row starts a marquee and not a click or a drag of the row.</summary>
public static class MarqueeStart
{
    /// <summary>How far outside the handle, in pixels, a press still counts as on it.</summary>
    public const double HandleSlack = 3;

    /// <summary>
    /// Whether a point of a row is on its handle: the icon and the text of the name, where a press selects the row
    /// or drags it. They are one handle, with the gap between them. Where the name is beside the icon, as in the
    /// Details and List views, the handle is as high as the row: nobody grabs a file pixel-exactly. Where the name
    /// is below the icon, as on a tile, it is the box around the two.
    /// </summary>
    public static bool OnHandle(double x, double y, MarqueeBox? icon, MarqueeBox? name, double rowHeight)
    {
        if ((icon ?? name) is not { } first)
        {
            return false;
        }

        var second = name ?? first;
        var left = Math.Min(first.X, second.X);
        var right = Math.Max(first.Right, second.Right);
        var top = Math.Min(first.Y, second.Y);
        var bottom = Math.Max(first.Bottom, second.Bottom);
        // One above the other only when their heights do not overlap; alone, a box stands for a line.
        var stacked = icon is { } above && name is { } below && (above.Bottom <= below.Y || below.Bottom <= above.Y);
        if (!stacked)
        {
            (top, bottom) = (Math.Min(top, 0), Math.Max(bottom, rowHeight));
        }

        return x >= left - HandleSlack && x <= right + HandleSlack && y >= top - HandleSlack && y <= bottom + HandleSlack;
    }

    /// <summary>
    /// The part of a text block's width its text takes up. A name's text block is as wide as its column; the name
    /// is only as wide as its text, and the rest of the column is empty space.
    /// </summary>
    public static (double From, double To) TextSpan(double blockWidth, double textWidth, TextSide side)
    {
        var width = Math.Min(Math.Max(0, textWidth), Math.Max(0, blockWidth));
        return side switch
        {
            TextSide.Center => ((blockWidth - width) / 2, (blockWidth + width) / 2),
            TextSide.Right => (blockWidth - width, blockWidth),
            _ => (0, width),
        };
    }

    /// <summary>How far the pointer moves, in pixels, before a press is a drag.</summary>
    public const double DragThreshold = 4;

    /// <summary>
    /// Whether a press on a row may become a marquee once the pointer moves. The icon and the name are the row
    /// itself: pressing them selects the row or drags it, as before. The rest of the row is empty space.
    /// </summary>
    public static bool FromRow(bool mouseOrPen, bool leftButton, bool onIconOrName, bool renaming) =>
        mouseOrPen && leftButton && !onIconOrName && !renaming;

    public static bool HasMoved(double startX, double startY, double x, double y) =>
        Math.Abs(x - startX) >= DragThreshold || Math.Abs(y - startY) >= DragThreshold;
}
