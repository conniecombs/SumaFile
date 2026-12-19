using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace SimpleFile.App;

/// <summary>
/// Horizontal splitter hit target, the north-south twin of <see cref="PaneResizeGrip"/>: subclassed so
/// <see cref="UIElement.ProtectedCursor"/> can show the north-south resize pointer. The docked bottom plugin panel uses it.
/// </summary>
public sealed class RowResizeGrip : Grid
{
    public RowResizeGrip()
    {
        MinHeight = 8;
        ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
        ResizeGripLine.Attach(this, Orientation.Horizontal);
    }
}
