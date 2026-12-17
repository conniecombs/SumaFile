namespace SimpleFile.Core;

public readonly record struct SpaceTile(int Index, double X, double Y, double Width, double Height);

/// <summary>Squarified treemap with indices referring to the original list, including zero-size rows.</summary>
public static class TreemapLayout
{
    public static IReadOnlyList<SpaceTile> Fit(IReadOnlyList<SpaceItem> items, double width, double height)
    {
        if (width <= 0 || height <= 0 || !double.IsFinite(width * height)) return [];
        var order = Enumerable.Range(0, items.Count).Where(i => items[i].Bytes > 0)
            .OrderByDescending(i => items[i].Bytes).ToArray();
        if (order.Length == 0) return [];
        var unit = width * height / order.Sum(i => (double)items[i].Bytes);
        var areas = order.Select(i => items[i].Bytes * unit).ToArray();
        var tiles = new List<SpaceTile>(order.Length);
        double x = 0, y = 0;
        for (var first = 0; first < order.Length && width > 0 && height > 0;)
        {
            var vertical = width >= height;
            var length = Math.Min(width, height);
            var area = areas[first];
            var worst = Aspect(area, areas[first]);
            var next = first + 1;
            while (next < areas.Length)
            {
                var trial = Aspect(area + areas[next], areas[next]);
                if (trial > worst) break;
                worst = trial;
                area += areas[next++];
            }

            var limit = Math.Max(width, height);
            var strip = next == areas.Length ? limit : Math.Min(limit, area / length);
            double offset = 0;
            for (var i = first; i < next; i++)
            {
                var remain = Math.Max(0, length - offset);
                var side = i == next - 1 ? remain : Math.Min(remain, length * areas[i] / area);
                tiles.Add(vertical ? new(order[i], x, y + offset, strip, side)
                    : new(order[i], x + offset, y, side, strip));
                offset += side;
            }
            if (vertical) { x += strip; width -= strip; }
            else { y += strip; height -= strip; }
            first = next;

            double Aspect(double total, double smallest)
            {
                var square = total * total / (length * length);
                return Math.Max(areas[first] / square, square / smallest);
            }
        }
        return tiles;
    }
}
