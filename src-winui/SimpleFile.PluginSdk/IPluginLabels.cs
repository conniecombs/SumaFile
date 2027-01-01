namespace SimpleFile.PluginSdk;

/// <summary>An existing SumaFile label. Use the pair returned by <see cref="IPluginLabels.ListLabelsAsync"/>.</summary>
/// <param name="Id">Positive identifier assigned by the host.</param>
/// <param name="Name">Display name when the label was listed.</param>
public sealed record PluginLabel(long Id, string Name);

/// <summary>Requested additions for one selected local file. Existing labels are preserved.</summary>
/// <param name="Path">Exact full path from the command selection.</param>
/// <param name="Labels">One or more distinct existing labels to add.</param>
public sealed record PluginLabelAddition(string Path, PluginLabel[] Labels);

/// <summary>
/// Optional capability of <see cref="IPluginHost.Workspace"/>. Both methods are callable from any thread.
/// They use the active window's label library. This capability cannot create, rename or remove labels.
/// </summary>
public interface IPluginLabels
{
    /// <summary>Refreshes and returns a copy of the current label definitions.</summary>
    Task<PluginLabel[]> ListLabelsAsync(CancellationToken ct);

    /// <summary>
    /// Adds reviewed labels to selected local files in one undoable edit. Returns the number of files changed.
    /// Paths must be distinct and still selected. Unknown or renamed labels and duplicate IDs on a file are
    /// rejected. Cancellation before submission stops the operation. After submission the call waits for the result.
    /// </summary>
    Task<int> AddLabelsAsync(PluginLabelAddition[] additions, CancellationToken ct);
}
