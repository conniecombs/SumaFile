using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace SimpleFile.App;

/// <summary>
/// Vertical splitter hit target. Subclassed so <see cref="UIElement.ProtectedCursor"/>
/// can show the west-east resize pointer.
/// </summary>
public sealed class PaneResizeGrip : Grid
{
    public PaneResizeGrip()
    {
        MinWidth = 8;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeWestEast);
        ResizeGripLine.Attach(this, Orientation.Vertical);
    }
}

internal static class ResizeGripLine
{
    internal static void Attach(Grid grip, Orientation direction)
    {
        grip.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        grip.PointerEntered += (_, _) => SetLine(hover: true);
        grip.PointerExited += (_, _) => SetLine(hover: false);

        void SetLine(bool hover)
        {
            var key = hover ? "SfAccentBrush" : "SfBorderBrush";
            var fill = Application.Current?.Resources.TryGetValue(key, out var value) == true ? value as Brush : null;
            var thickness = hover ? 2 : 1;
            foreach (var line in grip.Children.OfType<Rectangle>())
            {
                if (fill is not null) line.Fill = fill;
                if (direction == Orientation.Vertical) line.Width = thickness;
                else line.Height = thickness;
            }
        }
    }
}
