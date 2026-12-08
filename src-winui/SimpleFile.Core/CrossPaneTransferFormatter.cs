namespace SimpleFile.Core;

public static class CrossPaneTransferFormatter
{
    public static PaneId OtherPaneFor(PaneId pane) =>
        pane == PaneId.Secondary ? PaneId.Primary : PaneId.Secondary;

    public static string CommandLabel(string verb, PaneId targetPane, string? destination = null)
    {
        var label = $"{verb} to {TargetPaneName(targetPane)}";
        return string.IsNullOrWhiteSpace(destination)
            ? label
            : $"{label}: {destination}";
    }

    /// <summary>
    /// The label of the comparison that copies nothing: "Compare with right pane: D:\Sorted…". It ends with an
    /// ellipsis because it shows a result to act on, and changes nothing by itself.
    /// </summary>
    public static string CompareLabel(PaneId targetPane, string? destination = null)
    {
        var label = $"Compare with {TargetPaneName(targetPane)}";
        return string.IsNullOrWhiteSpace(destination)
            ? label + "…"
            : $"{label}: {destination}…";
    }

    public static string TargetPaneName(PaneId pane) =>
        pane == PaneId.Primary ? "left pane" : "right pane";
}
