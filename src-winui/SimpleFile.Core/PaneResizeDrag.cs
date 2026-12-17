namespace SimpleFile.Core;

internal enum ResizeEdge { Sidebar, Preview, Pane, Column }

/// <summary>
/// A drag starts at the width before the press. Measuring displacement instead of the pointer's
/// absolute position keeps the grab point fixed anywhere in the grip, even after reaching a limit.
/// </summary>
internal sealed class PaneResizeDrag(ResizeEdge edge, uint pointerId, double startX, double startWidth)
{
    private bool _ended;

    internal ResizeEdge Edge => edge;
    internal bool Changed { get; private set; }

    internal bool TryMove(uint id, double x, double available, out double width)
    {
        width = startWidth;
        if (_ended || id != pointerId || !double.IsFinite(x)) return false;
        var delta = x - startX;
        if (edge == ResizeEdge.Pane && (!double.IsFinite(available) || available <= 0)) return false;
        width = edge switch
        {
            ResizeEdge.Sidebar => UiSettings.NormalizeSidebarWidth(startWidth + delta),
            ResizeEdge.Preview => UiSettings.NormalizePreviewWidth(startWidth - delta),
            // Zero is a saved preference for a proportional split, never a width requested by a drag.
            ResizeEdge.Pane => UiSettings.ResolveDualPanePrimaryWidth(Math.Max(1, startWidth + delta),
                UiSettings.DualPaneDefaultPercent, available),
            _ => startWidth + delta, // Each column has its own min and max in ColumnLayout.Resize.
        };
        Changed = Math.Abs(width - startWidth) > 0.01;
        return true;
    }

    // PointerReleased, PointerCanceled and PointerCaptureLost can all signal the end of the same gesture.
    internal bool TryEnd(uint id)
    {
        if (_ended || id != pointerId) return false;
        _ended = true;
        return true;
    }
}
