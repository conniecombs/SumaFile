using System.Diagnostics;
using SimpleFile.Core;
using SimpleFile.PluginHost.Discovery;

namespace SimpleFile.App;

/// <summary>
/// The choices of Settings that change how every file list reads and behaves, and the start without plugins.
/// </summary>
public sealed partial class MainWindow
{
    private string? _presentedSizeFormat;
    private string? _presentedDateFormat;
    private bool? _presentedSingleClickOpen;

    /// <summary>True when this SumaFile was started with <c>--no-plugins</c>: no plugin was read or run.</summary>
    internal static bool StartedWithoutPlugins { get; } =
        PluginDiscovery.StartsWithoutPlugins(Environment.GetCommandLineArgs()) || BackgroundActivation.Selected;

    /// <summary>
    /// Makes the way sizes and dates are written, and one click or two to open, what the settings say. It runs
    /// before the rows of a sync are made, and costs three comparisons when nothing changed.
    /// </summary>
    private void PresentFileListChoices(UiSettings settings)
    {
        if (!ReferenceEquals(_presentedSizeFormat, settings.SizeFormat)
            || !ReferenceEquals(_presentedDateFormat, settings.DateFormat))
        {
            _presentedSizeFormat = settings.SizeFormat;
            _presentedDateFormat = settings.DateFormat;
            EntryPresentation.Configure(settings.SizeFormat, settings.DateFormat);
        }

        if (_presentedSingleClickOpen != settings.SingleClickOpen)
        {
            _presentedSingleClickOpen = settings.SingleClickOpen;
            PrimaryPane.SingleClickOpen = settings.SingleClickOpen;
            SecondaryPane.SingleClickOpen = settings.SingleClickOpen;
        }
    }

    /// <summary>
    /// After Settings was saved, a settings file imported or an import undone. With <paramref name="listAgain"/>
    /// the rows on screen were ordered and written the old way, so the panes are listed again.
    /// </summary>
    private void ApplyFileListChoices(bool listAgain)
    {
        if (_workspace is not { } workspace)
        {
            return;
        }

        PresentFileListChoices(workspace.Settings);
        if (!listAgain)
        {
            return;
        }

        _ = RunUiActionAsync("Refresh", async () =>
        {
            await workspace.RefreshAsync(PaneId.Primary);
            if (workspace.DualPaneEnabled)
            {
                await workspace.RefreshAsync(PaneId.Secondary);
            }
        });
    }

    /// <summary>
    /// Starts SumaFile again with <c>--no-plugins</c> and closes this window the way the user would, so that what
    /// a close saves and stops is saved and stopped.
    /// </summary>
    private void RestartWithoutPlugins()
    {
        var path = Environment.ProcessPath
            ?? throw new InvalidOperationException("SumaFile cannot tell where it was started from.");
        Process.Start(new ProcessStartInfo(path, PluginDiscovery.NoPluginsArgument) { UseShellExecute = false })?.Dispose();
        Close();
    }
}
