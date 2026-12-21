namespace SimpleFile.PluginSdk;

/// <summary>
/// Optional capability on <see cref="IPluginHost.Dialogs"/>. The host names the requesting plugin and
/// asks once per run whether it may add labels to files under the current local folder.
/// </summary>
public interface IPluginFolderLabels
{
    /// <summary>
    /// Returns null on decline. The folder must be the active folder. Request a new scope to resume.
    /// Pass automatic=true if any additions may be made without reviewing the individual files.
    /// </summary>
    Task<IPluginLabelFolder?> ConfirmLabelFolderAsync(string folder, bool recursive, bool automatic, CancellationToken ct);
}

/// <summary>
/// A single approved folder run. AddLabelsAsync accepts ordinary local files in the approved directory
/// instead of requiring individual selection. Subdirectories require recursive consent. Each call is
/// independently undoable. Dispose as soon as the command finishes. Navigation invalidates the scope.
/// </summary>
public interface IPluginLabelFolder : IPluginLabels, IDisposable
{
    /// <summary>The approved local directory.</summary>
    string Root { get; }
}
