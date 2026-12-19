using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class SettingsWindow
{
    private const string RepositoryUrl = "https://github.com/conniecombs/SumaFile";
    private const string DownloadUrl = RepositoryUrl + "/releases/latest";
    private FileOperationService? _fileOps;
    private bool _checkedUpdateIsInstallable;

    public Func<XamlRoot, Task>? ManageMemory { get; set; }

    private async void OnManageMemory(object sender, RoutedEventArgs e)
    {
        if (Content?.XamlRoot is { } root && ManageMemory is { } show)
        {
            MemoryStatusText.Visibility = Visibility.Collapsed;
            await _uiActions.RunAsync("Memory and performance", () => show(root),
                message => ShowStorageError(MemoryStatusText, $"Couldn’t open memory settings. {message}"));
        }
    }

    private async void OnManageIndex(object sender, RoutedEventArgs e)
    {
        if (Content?.XamlRoot is { } root && ManageIndex is { } show)
        {
            IndexStatusText.Visibility = Visibility.Collapsed;
            await _uiActions.RunAsync("Manage indexed locations", () => show(root, PickPluginFolderAsync),
                message => ShowStorageError(IndexStatusText, $"Couldn’t open indexed locations. {message}"));
        }
    }

    private static void ShowStorageError(TextBlock status, string message)
    {
        status.Text = message;
        status.Visibility = Visibility.Visible;
    }

    public Func<XamlRoot, Func<Task<string?>>, Task>? ManageIndex { get; set; }

    /// <summary>The transfers that are running and waiting, for the question "Download and install" asks.</summary>
    public Func<(int Active, int Queued)>? UnfinishedTransfers { get; set; }

    /// <summary>Saves what closing the window saves (layout, settings, window placement); the setup ends the app.</summary>
    public Func<Task>? SaveBeforeUpdateAction { get; set; }

    /// <summary>The setup is running and will end the app: transfers are stopped as on close, not cancelled.</summary>
    public Action? UpdateInstallStartedAction { get; set; }

    // No settings field stores this yet, so it lasts for the session (across Settings reopenings).
    private static DateTimeOffset? s_lastUpdateCheck;

    private void ShowLastUpdateCheck()
    {
        if (s_lastUpdateCheck is not { } checkedAt)
        {
            LastUpdateCheckText.Visibility = Visibility.Collapsed;
            return;
        }

        LastUpdateCheckText.Text = $"Last checked: {checkedAt.LocalDateTime:g}";
        LastUpdateCheckText.Visibility = Visibility.Visible;
    }

    private static string NoticesPath => Path.Combine(AppContext.BaseDirectory, "THIRD-PARTY-NOTICES.txt");
    private FileInspectorWindow? _notices;

    private void OnNoticesClicked(object sender, RoutedEventArgs e)
    {
        if (_notices is null)
        {
            _notices = new FileInspectorWindow(NoticesPath);
            _notices.Closed += (_, _) => _notices = null;
        }
        _notices.Activate();
    }

    private async Task LoadVersionAsync(FileOperationService fileOps, CancellationToken cancellationToken = default)
    {
        try
        {
            NoticesButton.Visibility = File.Exists(NoticesPath) ? Visibility.Visible : Visibility.Collapsed;
            var version = ReleaseText.DisplayVersion(await fileOps.GetAppVersionAsync(cancellationToken).ConfigureAwait(true));
            CurrentVersionText.Text = $"Version {version}";
            AboutVersionText.Text = CurrentVersionText.Text;
            ShowLastUpdateCheck();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            CurrentVersionText.Text = "Version unavailable";
            AboutVersionText.Text = "Version unavailable";
            UpdateStatusText.Text = $"Couldn’t read the installed version. {exception.Message}";
        }
    }

    /// <summary>
    /// Lists the plugin archive formats under the built-in ones: "{format} archives: {owner} plugin" for each
    /// format a plugin engine serves, and the note of each first-party format no engine serves.
    /// </summary>
    private async Task LoadArchiveSupportAsync(FileOperationService fileOps, CancellationToken cancellationToken = default)
    {
        try
        {
            var capabilities = await fileOps.GetArchiveCapabilitiesAsync(cancellationToken).ConfigureAwait(true);
            var lines = new List<string>();
            foreach (var row in capabilities.Formats)
            {
                var engine = row.Engine ?? "";
                if (engine.StartsWith("plugin:", StringComparison.Ordinal))
                {
                    lines.Add($"{row.Format} archives: {engine["plugin:".Length..]} plugin");
                }
                else if (engine == "unavailable" && !string.IsNullOrWhiteSpace(row.Note))
                {
                    lines.Add(row.Note);
                }
            }

            ArchivePluginFormatsText.Text = string.Join(Environment.NewLine, lines);
            ArchivePluginFormatsText.Visibility = lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The built-in line above still holds; plugin formats are simply not listed.
            ArchivePluginFormatsText.Text = "";
            ArchivePluginFormatsText.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnCheckUpdatesClicked(object sender, RoutedEventArgs e)
    {
        if (_fileOps == null) return;
        CheckUpdatesButton.IsEnabled = false;
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        _checkedUpdateIsInstallable = false;
        UpdateStatusText.Text = "Checking for updates…";
        try
        {
            var update = await _fileOps.CheckForUpdateAsync().ConfigureAwait(true);
            if (update != null)
            {
                InstallUpdateButton.Visibility = Visibility.Visible;
                InstallUpdateButton.IsEnabled = true;
                _checkedUpdateIsInstallable = update.Installable;
                InstallUpdateButton.Content = update.Installable ? "Download and install" : "Open download page";
                var release = string.IsNullOrWhiteSpace(update.Version)
                    ? "An update"
                    : $"Version {ReleaseText.DisplayVersion(update.Version)}";
                UpdateStatusText.Text = update.Installable
                    ? $"{release} is available. SumaFile checks the signed installer before running it."
                    : $"{release} is available. Download it from the release page.";
            }
            else
            {
                UpdateStatusText.Text = "No newer version found.";
            }

            s_lastUpdateCheck = DateTimeOffset.Now;
            ShowLastUpdateCheck();
        }
        catch (OperationCanceledException)
        {
            UpdateStatusText.Text = "Update check cancelled.";
        }
        catch (Exception exception)
        {
            UpdateStatusText.Text = $"Couldn’t check for updates. {exception.Message}";
        }
        finally
        {
            CheckUpdatesButton.IsEnabled = true;
        }
    }

    private async void OnInstallUpdateClicked(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Install update", InstallUpdateAsync, message => UpdateStatusText.Text = message);

    private async Task InstallUpdateAsync()
    {
        if (_fileOps == null) return;
        if (_checkedUpdateIsInstallable && !await ConfirmUpdateOverTransfersAsync())
        {
            return;
        }

        var installerStarted = false;
        InstallUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = _checkedUpdateIsInstallable
            ? "Downloading and verifying the installer…"
            : "Opening the download page…";
        try
        {
            if (_checkedUpdateIsInstallable)
            {
                var progress = new Progress<long[]>(values =>
                {
                    if (values.Length >= 2)
                    {
                        var downloaded = values[0];
                        var total = values[1];
                        UpdateStatusText.Text = total > 0
                            ? $"Downloading update: {downloaded:N0} of {total:N0} bytes"
                            : $"Downloading update: {downloaded:N0} bytes";
                    }
                });
                // The setup ends this process without asking it: what a close would save is saved now.
                if (SaveBeforeUpdateAction is { } save)
                {
                    try
                    {
                        await save().ConfigureAwait(true);
                    }
                    catch (Exception saveError) when (saveError is not OperationCanceledException)
                    {
                        // An update is not held back by a layout that could not be saved.
                    }
                }

                await _fileOps.InstallUpdateAsync(progress).ConfigureAwait(true);
                installerStarted = true;
                UpdateInstallStartedAction?.Invoke();
                UpdateStatusText.Text = "The installer is running. SumaFile closes and opens again when the update has finished.";
            }
            else
            {
                await _fileOps.OpenExternalUrlAsync(DownloadUrl).ConfigureAwait(true);
                UpdateStatusText.Text = "Download the latest release from the page that opened.";
            }
        }
        catch (Exception exception)
        {
            InstallUpdateButton.Content = "Open download page";
            _checkedUpdateIsInstallable = false;
            UpdateStatusText.Text = $"The update couldn't be installed here. Download it from {DownloadUrl} instead. {exception.Message}";
        }
        finally
        {
            // A second run of the setup beside the first helps nobody: the button stays off once it runs.
            InstallUpdateButton.IsEnabled = !installerStarted;
        }
    }

    private async Task<bool> ConfirmUpdateOverTransfersAsync()
    {
        var (active, queued) = UnfinishedTransfers?.Invoke() ?? (0, 0);
        if (UpdateInstallGuard.ConfirmText(active, queued) is not { } question)
        {
            return true;
        }

        var dialog = new ContentDialog
        {
            Title = "Install the update now?",
            Content = question,
            PrimaryButtonText = "Install and stop transfers",
            CloseButtonText = "Not now",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        return await DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    private async void OnGitHubClicked(object sender, RoutedEventArgs e)
    {
        if (_fileOps is null)
        {
            return;
        }

        var link = sender as Control;
        if (link is not null)
        {
            link.IsEnabled = false;
        }

        AboutStatusText.Visibility = Visibility.Collapsed;
        try
        {
            await _fileOps.OpenExternalUrlAsync(RepositoryUrl).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            AboutStatusText.Text = $"Couldn’t open GitHub. {exception.Message}";
            AboutStatusText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (link is not null)
            {
                link.IsEnabled = true;
            }
        }
    }
}
