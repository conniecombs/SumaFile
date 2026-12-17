namespace SimpleFile.Core;

/// <summary>Keep both endpoints visible. Collapse only contiguous middle segments.</summary>
public readonly record struct BreadcrumbLayout(int FirstTail, double RootWidth, double LastWidth)
{
    public const double ArrowWidth = 20, MoreWidth = 30;
    public bool Collapsed => FirstTail > 1;

    public static BreadcrumbLayout Fit(IReadOnlyList<double> measured, double width)
    {
        if (measured.Count == 0) return default;
        width = Math.Max(1, width);
        if (measured.Count == 1) return new(1, width, width);
        if (measured.Sum() + (measured.Count - 1) * ArrowWidth <= width)
            return new(1, measured[0], measured[^1]);
        var last = measured.Count - 1;
        var space = Math.Max(2, width - ArrowWidth - (last > 1 ? MoreWidth + ArrowWidth : 0));
        var rootWidth = Math.Min(measured[0], Math.Max(space * .38, space - measured[^1]));
        var lastWidth = Math.Min(measured[last], space - rootWidth);
        var remaining = space - rootWidth - lastWidth;
        var tail = last;
        while (tail > 2 && remaining >= measured[tail - 1] + ArrowWidth)
            remaining -= measured[--tail] + ArrowWidth;
        return new(tail, rootWidth, lastWidth);
    }
}
