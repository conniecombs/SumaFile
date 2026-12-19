using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace SimpleFile.App;

/// <summary>Wrap settings buttons at their measured widths, preserving keyboard order as text scales.</summary>
public sealed class SettingsActionRow : Panel
{
    private const double Gap = 8;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var child in Children) child.Measure(availableSize);
        return LayoutButtons(availableSize.Width, arrange: false);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        LayoutButtons(finalSize.Width, arrange: true);
        return finalSize;
    }

    private Size LayoutButtons(double width, bool arrange)
    {
        double x = 0, y = 0, height = 0, used = 0;
        foreach (var child in Children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > width)
            {
                x = 0;
                y += height + Gap;
                height = 0;
            }
            if (arrange) child.Arrange(new Rect(x, y, size.Width, size.Height));
            used = Math.Max(used, x + size.Width);
            x += size.Width + Gap;
            height = Math.Max(height, size.Height);
        }
        return new Size(used, y + height);
    }
}
