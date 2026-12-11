using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.PluginHost.Discovery;
using Windows.Storage;
using Windows.Storage.Pickers;

namespace SimpleFile.App;

/// <summary>
/// The pages of Settings that keep something other than the app's own UI settings: Transfers (the transfer
/// defaults), Backup &amp; reset (all settings as one file) and Diagnostics.
/// </summary>
public sealed partial class SettingsWindow
{
    /// <summary>Applies a settings file to the running app and says what it did. Set by the window's opener.</summary>
    public Func<string, Task<SettingsImportResult>>? ImportSettingsAction { get; set; }

    /// <summary>All of the app's own settings as a settings file. Set by the window's opener.</summary>
    public Func<Task<string>>? ExportSettingsAction { get; set; }

    /// <summary>Puts the settings back as they were before the last import. Set by the window's opener.</summary>
    public Func<Task<bool>>? UndoImportAction { get; set; }

    /// <summary>The settings the app runs with now, read again after an import changed them.</summary>
    public Func<UiSettings?>? CurrentSettings { get; set; }

    /// <summary>Starts SumaFile again without plugins and closes this one. Set by the window's opener.</summary>
    public Action? RestartWithoutPluginsAction { get; set; }

    /// <summary>True when this SumaFile was started without plugins.</summary>
    public bool StartedWithoutPlugins { get; set; }

    /// <summary>Shows a page by the tag of its navigation item, as a click on the item does. For the UI smoke.</summary>
    internal bool SmokeShowPage(string tag)
    {
        var item = SettingsNavigation.MenuItems
            .OfType<NavigationViewItem>()
            .FirstOrDefault(candidate => string.Equals(CategoryName(candidate), tag, StringComparison.Ordinal));
        if (item is null)
        {
            return false;
        }

        SettingsNavigation.SelectedItem = item;
        ShowCategory(tag);
        return true;
    }

    internal Panel SmokeTransferOptionsHost => TransferOptionsHost;

    internal bool SmokeResetPageEnabled => ResetPageButton.IsEnabled;

    private TransferOptionsForm? _transferForm;
    private TransferPolicy? _loadedTransferPolicy;
    private string _loadedLogLevel = DiagnosticSettings.DefaultLogLevel;

    private string LogLevel =>
        DiagnosticSettings.NormalizeLogLevel(((ComboBoxItem?)LogLevelComboBox.SelectedItem)?.Tag?.ToString());

    /// <summary>The transfer defaults as the Transfers page stands, when they differ from the saved ones.</summary>
    private TransferPolicy? ChangedTransferDefaults =>
        _transferForm is { } form && _loadedTransferPolicy is { } loaded && form.Read() is var now && now != loaded
            ? now
            : null;

    /// <summary>True when the Transfers or the Diagnostics page holds a change that Save would write.</summary>
    private bool HasUnsavedOwnSettings =>
        ChangedTransferDefaults is not null
        || !string.Equals(LogLevel, _loadedLogLevel, StringComparison.Ordinal);

    /// <summary>
    /// Fills the Transfers and Diagnostics pages from the store. A store that cannot be read leaves the pages
    /// without their controls and says so on them: the other pages still work.
    /// </summary>
    private async Task LoadOwnSettingsAsync(ISettingsBackend backend, CancellationToken cancellationToken)
    {
        try
        {
            var policy = await TransferPolicyStore.LoadAsync(backend, cancellationToken).ConfigureAwait(true);
            _loadedTransferPolicy = policy.Normalize();
            ShowTransferForm(_loadedTransferPolicy);
            TransferOptionsStatusText.Visibility = Visibility.Collapsed;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _transferForm = null;
            _loadedTransferPolicy = null;
            TransferOptionsHost.Children.Clear();
            TransferOptionsStatusText.Text = $"The transfer defaults could not be read: {exception.Message}";
            TransferOptionsStatusText.Visibility = Visibility.Visible;
        }

        try
        {
            _loadedLogLevel = DiagnosticSettings.NormalizeLogLevel(
                await backend.GetSettingAsync(DiagnosticSettings.LogLevelKey, cancellationToken).ConfigureAwait(true));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _loadedLogLevel = DiagnosticSettings.DefaultLogLevel;
        }

        SelectLogLevel(_loadedLogLevel);
        RestartWithoutPluginsButton.IsEnabled = RestartWithoutPluginsAction is not null && !StartedWithoutPlugins;
        if (StartedWithoutPlugins)
        {
            WithoutPluginsText.Text =
                "SumaFile was started without plugins: none was read or run. Close it and start it as usual to have them back.";
        }

        if (StartedWithoutPlugins)
        {
            ShowPluginsStatus("SumaFile was started without plugins: none was read or run. Close it and start it as usual to have them back.");
        }

        await RefreshUndoImportAsync(backend, cancellationToken).ConfigureAwait(true);
    }

    private void ShowTransferForm(TransferPolicy policy)
    {
        _transferForm = new TransferOptionsForm(policy, _fileOps, forOneTask: false);
        TransferOptionsHost.Children.Clear();
        TransferOptionsHost.Children.Add(_transferForm.Content);
    }

    private void SelectLogLevel(string level)
    {
        LogLevelComboBox.SelectedItem = LogLevelComboBox.Items
            .OfType<ComboBoxItem>()
            .FirstOrDefault(item => string.Equals(item.Tag?.ToString(), level, StringComparison.Ordinal))
            ?? LogLevelComboBox.Items.OfType<ComboBoxItem>().FirstOrDefault();
    }

    /// <summary>
    /// Writes what the Transfers and Diagnostics pages changed. Called by the window's opener after Save, beside the
    /// app's own UI settings; only a value that changed is written.
    /// </summary>
    public async Task SaveOwnSettingsAsync(ISettingsBackend backend, CancellationToken cancellationToken = default)
    {
        if (ChangedTransferDefaults is { } policy)
        {
            await TransferPolicyStore.SaveAsync(backend, policy, cancellationToken).ConfigureAwait(true);
            _loadedTransferPolicy = policy;
        }

        var level = LogLevel;
        if (!string.Equals(level, _loadedLogLevel, StringComparison.Ordinal))
        {
            // The file service acts on this key the moment it is written.
            await backend.SetSettingAsync(DiagnosticSettings.LogLevelKey, level, cancellationToken).ConfigureAwait(true);
            _loadedLogLevel = level;
        }
    }

    private async Task RefreshUndoImportAsync(ISettingsBackend backend, CancellationToken cancellationToken = default)
    {
        try
        {
            UndoImportButton.IsEnabled = UndoImportAction is not null
                && await SettingsArchive.CanUndoImportAsync(backend, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            UndoImportButton.IsEnabled = false;
        }
    }

    /// <summary>
    /// Shows the settings the app runs with now, as the window does when it opens: after an import, or after one
    /// was undone, the store and the app changed under the pages.
    /// </summary>
    private async Task ShowSettingsAgainAsync()
    {
        if (CurrentSettings?.Invoke() is { } settings)
        {
            ApplySettingsSnapshot(settings);
            _loadedSettingsJson = System.Text.Json.JsonSerializer.Serialize(settings);
            _loadedStateJson = CurrentStateJson();
        }

        if (_fileOps is { } fileOps)
        {
            await LoadOwnSettingsAsync(fileOps, CancellationToken.None).ConfigureAwait(true);
        }
    }

    private void ShowSettingsFileStatus(string message)
    {
        SettingsFileStatusText.Text = message;
        SettingsFileStatusText.Visibility = Visibility.Visible;
    }

    private async void OnExportSettingsClicked(object sender, RoutedEventArgs e)
    {
        if (ExportSettingsAction is not { } export)
        {
            return;
        }

        ExportSettingsButton.IsEnabled = false;
        try
        {
            if (HasUnsavedChanges)
            {
                ShowSettingsFileStatus("Save or discard the changes on these pages first: the file holds the settings as they are saved.");
                return;
            }

            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"sumafile-settings-{DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
            };
            picker.FileTypeChoices.Add("SumaFile settings", [".json"]);
            if (OwnerHwnd != 0)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, OwnerHwnd);
            }

            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            await FileIO.WriteTextAsync(file, await export());
            ShowSettingsFileStatus($"Exported to {file.Name}.");
        }
        catch (Exception exception)
        {
            ShowSettingsFileStatus($"The settings could not be exported: {exception.Message}");
        }
        finally
        {
            ExportSettingsButton.IsEnabled = true;
        }
    }

    private async void OnImportSettingsClicked(object sender, RoutedEventArgs e)
    {
        if (ImportSettingsAction is not { } import)
        {
            return;
        }

        ImportSettingsButton.IsEnabled = false;
        try
        {
            if (!await MayReplaceUnsavedChangesAsync("Import settings", "An import replaces them."))
            {
                return;
            }

            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".json");
            if (OwnerHwnd != 0)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, OwnerHwnd);
            }

            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            // Looked at before it is read: a file of gigabytes is not a settings file, and reading it would hang.
            var properties = await file.GetBasicPropertiesAsync();
            if (properties.Size > (ulong)SettingsArchive.MaxLength * 4)
            {
                ShowSettingsFileStatus("The file is too large to be a SumaFile settings file.");
                return;
            }

            var result = await import(await FileIO.ReadTextAsync(file));
            ShowSettingsFileStatus(result.Error is null ? $"{file.Name}: {result.Summary()}" : result.Summary());
            if (result.Applied > 0)
            {
                await ShowSettingsAgainAsync();
            }
        }
        catch (Exception exception)
        {
            ShowSettingsFileStatus($"The settings could not be imported: {exception.Message}");
            // What was written was put back where it could be: the pages show what the app runs with now.
            await ShowSettingsAgainSafelyAsync();
        }
        finally
        {
            ImportSettingsButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// True when the pages hold no unsaved change, or the user agrees to lose them. An import, and undoing one,
    /// fills every page from the store again: changes that were not saved went without a word.
    /// </summary>
    private async Task<bool> MayReplaceUnsavedChangesAsync(string title, string consequence)
    {
        if (!HasUnsavedChanges)
        {
            return true;
        }

        var dialog = new ContentDialog
        {
            Title = title,
            Content = $"You have changes on these pages that are not saved. {consequence}",
            PrimaryButtonText = "Continue",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
        };
        return await DialogHost.ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    /// <summary>As <see cref="ShowSettingsAgainAsync"/>, from a place where a second failure has nobody to report to.</summary>
    private async Task ShowSettingsAgainSafelyAsync()
    {
        try
        {
            await ShowSettingsAgainAsync();
        }
        catch (Exception)
        {
            // The pages keep what they show; the message above already says the import failed.
        }
    }

    private async void OnUndoImportClicked(object sender, RoutedEventArgs e)
    {
        if (UndoImportAction is not { } undo)
        {
            return;
        }

        UndoImportButton.IsEnabled = false;
        try
        {
            if (!await MayReplaceUnsavedChangesAsync("Undo last import", "Undoing the import replaces them."))
            {
                return;
            }

            var undone = await undo();
            ShowSettingsFileStatus(undone
                ? "The settings are as they were before the import."
                : "There is no import to undo.");
            if (undone)
            {
                // Only then: with nothing undone, nothing changed, and the pages keep what was typed into them.
                await ShowSettingsAgainAsync();
            }
        }
        catch (Exception exception)
        {
            ShowSettingsFileStatus($"The import could not be undone: {exception.Message}");
            await ShowSettingsAgainSafelyAsync();
        }
        finally
        {
            // Whatever happened, the button says whether there is an import to undo: left off after a failure,
            // the undo could not be tried again without closing Settings.
            if (_fileOps is { } fileOps)
            {
                await RefreshUndoImportAsync(fileOps);
            }
        }
    }

    /// <summary>The top-level page that is showing: "Plugins" for a plugin's own page.</summary>
    private string CurrentPage =>
        TopLevelCategory(CategoryName(SettingsNavigation.SelectedItem as NavigationViewItem));

    /// <summary>True for a page whose settings "Reset this page" can put back.</summary>
    private static bool PageHasDefaults(string page) =>
        UiSettings.PagesWithDefaults.Contains(page) || page is "Transfers" or "Diagnostics";

    private void OnResetPageClicked(object sender, RoutedEventArgs e)
    {
        var page = CurrentPage;
        switch (page)
        {
            case "Transfers":
                // The saved defaults stay what the page compares with, so Save writes the reset.
                ShowTransferForm(new TransferPolicy().Normalize());
                return;
            case "Diagnostics":
                SelectLogLevel(DiagnosticSettings.DefaultLogLevel);
                return;
            case "Toolbar":
                OnToolbarResetClicked(sender, e);
                return;
        }

        if (_loadedSettingsJson is null || !UiSettings.PagesWithDefaults.Contains(page))
        {
            return;
        }

        // The pages as they stand, with this page's settings put back: the other pages keep what the user set.
        var settings = System.Text.Json.JsonSerializer.Deserialize<UiSettings>(_loadedSettingsJson) ?? new UiSettings();
        ApplyTo(settings);
        if (UiSettings.ResetPage(settings, page))
        {
            ApplyPage(page, settings);
        }
    }

    private void ShowDiagnosticsStatus(string message)
    {
        DiagnosticsStatusText.Text = message;
        DiagnosticsStatusText.Visibility = Visibility.Visible;
    }

    /// <summary>The folder SumaFile keeps its own logs in.</summary>
    private static string LogFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SumaFile");

    /// <summary>The end of a log, or nothing when it is not there or cannot be read.</summary>
    private static string LogTail(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return "";
            }

            // Shared with the writer, and only its end: a log can be megabytes.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int tail = 256 * 1024;
            if (stream.Length > tail)
            {
                stream.Seek(-tail, SeekOrigin.End);
            }

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    private async Task<DiagnosticReportInput> GatherDiagnosticsAsync()
    {
        var version = "";
        var settings = new System.Collections.Generic.Dictionary<string, string?>(StringComparer.Ordinal);
        if (_fileOps is { } fileOps)
        {
            try
            {
                version = await fileOps.GetAppVersionAsync(CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception)
            {
                // The report then says the version is unknown.
            }

            try
            {
                foreach (var (key, value) in await fileOps.GetSettingsAsync(SettingsArchive.Keys, CancellationToken.None).ConfigureAwait(true))
                {
                    settings[key] = value;
                }
            }
            catch (Exception)
            {
                // The report then says no settings are set.
            }
        }

        var folder = LogFolder;
        var logs = await Task.Run(() => new[]
        {
            new DiagnosticLog("startup.log", LogTail(Path.Combine(folder, "startup.log"))),
            new DiagnosticLog("service.log", LogTail(Path.Combine(folder, "service.log"))),
            new DiagnosticLog("plugins.log", LogTail(PluginDiscovery.LogPath())),
        }).ConfigureAwait(true);

        return new DiagnosticReportInput
        {
            When = DateTimeOffset.Now,
            AppVersion = version,
            OperatingSystem = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            Culture = CultureInfo.CurrentCulture.Name,
            StartedWithoutPlugins = StartedWithoutPlugins,
            UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UserName = Environment.UserName,
            Plugins = _pluginManager?.Plugins
                .Select(record => new DiagnosticPlugin(
                    record.Id,
                    record.Discovered.Manifest?.Version ?? "",
                    record.Error is { Length: > 0 } error ? $"{record.State} ({error})" : record.State.ToString()))
                .ToList() ?? [],
            Settings = settings,
            Logs = logs,
        };
    }

    private async void OnSaveDiagnosticReportClicked(object sender, RoutedEventArgs e)
    {
        SaveDiagnosticReportButton.IsEnabled = false;
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = $"sumafile-diagnostics-{DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}",
            };
            picker.FileTypeChoices.Add("Text", [".txt"]);
            if (OwnerHwnd != 0)
            {
                WinRT.Interop.InitializeWithWindow.Initialize(picker, OwnerHwnd);
            }

            var file = await picker.PickSaveFileAsync();
            if (file is null)
            {
                return;
            }

            await FileIO.WriteTextAsync(file, DiagnosticReport.Build(await GatherDiagnosticsAsync()));
            ShowDiagnosticsStatus($"Saved {file.Name}. Read it before you send it.");
        }
        catch (Exception exception)
        {
            ShowDiagnosticsStatus($"The report could not be saved: {exception.Message}");
        }
        finally
        {
            SaveDiagnosticReportButton.IsEnabled = true;
        }
    }

    private void OnOpenLogFolderClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var folder = LogFolder;
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception exception)
        {
            ShowDiagnosticsStatus(exception.Message);
        }
    }

    private async void OnRestartWithoutPluginsClicked(object sender, RoutedEventArgs e)
    {
        if (RestartWithoutPluginsAction is not { } restart)
        {
            return;
        }

        try
        {
            var dialog = new ContentDialog
            {
                Title = "Restart without plugins?",
                Content = "SumaFile closes and starts again with no plugin read or run. Changes on these pages that are not saved are lost. "
                    + "Your plugins and their settings are not changed: the next ordinary start has them back.",
                PrimaryButtonText = "Restart",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = Content.XamlRoot,
            };
            if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary)
            {
                return;
            }

            _discardConfirmed = true;
            restart();
        }
        catch (Exception exception)
        {
            ShowDiagnosticsStatus($"SumaFile could not be restarted: {exception.Message}");
        }
    }
}
