#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    /// <summary>
    /// The Settings pages for transfers, the file lists, the settings file and diagnostics, with the real file
    /// service: each page is shown and looked at for controls it cuts off, names with numbers are listed in both
    /// orders, a settings file is exported, imported and the import undone, and the log detail is written and put
    /// back. The settings are left as they were found.
    /// </summary>
    private async Task SmokeSettingsPagesAsync(string root, List<object> results)
    {
        var workspace = _workspace ?? throw new InvalidOperationException("The workspace is not available");
        var fileOps = workspace.FileOps ?? throw new InvalidOperationException("The workspace has no file service");
        var version = await fileOps.GetAppVersionAsync(CancellationToken.None);
        var found = await workspace.ExportSettingsAsync(version);
        var primaryBefore = workspace.Primary.Path;
        var naturalBefore = workspace.Settings.NaturalSort;

        // Names with numbers, listed by the file service itself: its collator is asked for the order, and on
        // Windows that is ICU's numeric collation, which no test off Windows reaches.
        var folder = Path.Combine(root, "settings-pages", "numbered");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "scan100.txt", "scan10.txt", "scan2.txt", "scan1.txt", "Take 12.txt", "Take 3.txt" })
        {
            await File.WriteAllTextAsync(Path.Combine(folder, name), name);
        }

        string[] Names() => [.. workspace.VisibleEntriesFor(PaneId.Primary).Select(entry => entry.Name)];
        string[] byValue = ["scan1.txt", "scan2.txt", "scan10.txt", "scan100.txt", "Take 3.txt", "Take 12.txt"];
        string[] byCharacter = ["scan1.txt", "scan10.txt", "scan100.txt", "scan2.txt", "Take 12.txt", "Take 3.txt"];
        bool serviceSorted;
        try
        {
            workspace.Settings.NaturalSort = true;
            await workspace.NavigatePaneAsync(PaneId.Primary, folder);
            await SmokeWaitAsync(() => Names().Length == byValue.Length, "the numbered names to be listed");
            SmokeAssertNames(Names(), byValue, "Names with numbers, ordered by their value");
            serviceSorted = workspace.Primary.Listing is not null;

            workspace.Settings.NaturalSort = false;
            await workspace.RefreshAsync(PaneId.Primary);
            await SmokeWaitAsync(() => Names().SequenceEqual(byCharacter), "the names in the order of their characters");
            SmokeAssertNames(Names(), byCharacter, "Names with numbers, ordered character by character");
        }
        finally
        {
            workspace.Settings.NaturalSort = naturalBefore;
            if (!string.IsNullOrWhiteSpace(primaryBefore))
            {
                await workspace.NavigatePaneAsync(PaneId.Primary, primaryBefore);
            }

            SyncFromWorkspace();
        }

        // Sizes and dates, as the lists write them once the choice is made.
        SmokeAssert(EntryPresentation.FormatFileSize(1_500_000UL, "decimal") == 1.5.ToString("0.0") + " MB", "A decimal size reads " + EntryPresentation.FormatFileSize(1_500_000UL, "decimal"));
        SmokeAssert(EntryPresentation.FormatModified("2026-12-09 14:30", "iso") == "2026-12-09 14:30", "A date written year first");

        // Every new page, shown as a click on its item shows it, and held for the look at its controls.
        var pages = new List<string>();
        var showing = _fileOperationDialogs.ShowSettingsAsync("Transfers");
        try
        {
            SettingsWindow? settings = null;
            await SmokeWaitAsync(
                () => (settings = _fileOperationDialogs.OpenSettingsWindow) is { IsShown: true }
                    && settings.Content is FrameworkElement { IsLoaded: true },
                "the Settings window on its Transfers page");
            var page = (FrameworkElement)settings!.Content;
            await SmokeWaitAsync(
                () => settings.SmokeTransferOptionsHost.Children.Count == 1
                    && settings.SmokeTransferOptionsHost.ActualHeight > 0,
                "the transfer options on the Transfers page");
            // The opening page shows Advanced options…; Mode is on the advanced page, which is shown only once the
            // button is pressed. That page, and its Engine tuning, are held to the same rules as the others.
            var host = settings.SmokeTransferOptionsHost;
            Button Labelled(string label) =>
                SmokeDescendants<Button>(host).Single(button => Equals(button.Content, label));
            ComboBox Mode() => SmokeDescendants<ComboBox>(host).Single(box => Equals(box.Header, "Mode"));
            SmokeAssert(
                SmokeDescendants<Button>(host).Any(button => Equals(button.Content, "Advanced options…"))
                    && SmokeShown(Labelled("Advanced options…"), host),
                "The Transfers page does not show Advanced options…");
            SmokeAssert(!SmokeShown(Mode(), host), "The Transfers page shows Mode before Advanced options… is pressed");
            SmokeInvoke(Labelled("Advanced options…"));
            await SmokeWaitAsync(
                () => SmokeShown(Mode(), host) && SmokeShown(Labelled("Back"), host),
                "the advanced transfer options in Settings");
            await Task.Delay(400);
            var (advancedCutOff, advancedHeld) = SmokeFindings(page, content: null);
            SmokeAssert(advancedHeld >= 12, $"Only {advancedHeld} controls of Settings > Transfers > Advanced options were held to the rules");
            SmokeAssert(advancedCutOff.Count == 0, "Settings > Transfers > Advanced options cuts off: " + string.Join("; ", advancedCutOff));
            var tuning = SmokeDescendants<Expander>(host).Single(expander => Equals(expander.Header, "Engine tuning"));
            tuning.IsExpanded = true;
            await SmokeWaitAsync(
                () => SmokeDescendants<NumberBox>(host).Any(box => Equals(box.Header, "Folder scanners") && SmokeShown(box, host)),
                "the engine tuning in Settings");
            await Task.Delay(400);
            var (tuningCutOff, _) = SmokeFindings(page, content: null);
            SmokeAssert(tuningCutOff.Count == 0, "Settings > Transfers > Engine tuning cuts off: " + string.Join("; ", tuningCutOff));
            tuning.IsExpanded = false;
            await SmokeCaptureAsync(page, Path.Combine(root, "settings-transfers-advanced-polish.png"));
            SmokeInvoke(Labelled("Back"));
            await SmokeWaitAsync(
                () => SmokeShown(Labelled("Advanced options…"), host) && !SmokeShown(Mode(), host),
                "the opening transfer options in Settings again");
            SmokeAssert(!settings.HasUnsavedChanges, "Settings says it has changes before anything was changed");

            foreach (var tag in new[] { "Transfers", "Behavior", "Appearance", "Backup", "Diagnostics" })
            {
                SmokeAssert(settings.SmokeShowPage(tag), $"Settings has no page {tag}");
                await Task.Delay(400);
                var (cutOff, held) = SmokeFindings(page, content: null);
                SmokeAssert(held >= 2, $"Only {held} controls of Settings > {tag} were held to the rules");
                SmokeAssert(cutOff.Count == 0, $"Settings > {tag} cuts off: " + string.Join("; ", cutOff));
                await SmokeHoldWindowAsync(settings);
                await SmokeCaptureAsync(page, Path.Combine(root, $"settings-{tag.ToLowerInvariant()}-polish.png"));
                var canReset = tag != "Backup";
                SmokeAssert(settings.SmokeResetPageEnabled == canReset, $"Reset this page is {(canReset ? "off" : "on")} on {tag}");
                pages.Add(tag);
            }

            SmokeAssert(!settings.HasUnsavedChanges, "Showing the pages changed a setting");
        }
        finally
        {
            _fileOperationDialogs.CloseSettingsWindow();
            await showing.WaitAsync(TimeSpan.FromSeconds(10));
        }

        // A settings file out and in again: a setting changed after the export is back after the import, and
        // changed again when the import is undone.
        var confirmBefore = workspace.Settings.ConfirmDelete;
        var exported = await workspace.ExportSettingsAsync(version);
        SmokeAssert(SettingsArchive.Read(exported).Error is null, "The exported settings file cannot be read back");
        SmokeAssert(!exported.Contains("plugin.", StringComparison.Ordinal), "The exported settings file holds a plugin's setting");
        int applied;
        bool undone;
        try
        {
            workspace.Settings.ConfirmDelete = !confirmBefore;
            await workspace.SaveUiSettingsAsync();
            var imported = await workspace.ImportSettingsAsync(exported, version);
            SmokeAssert(imported.Error is null && imported.Applied > 0, $"The import: {imported.Summary()}");
            SmokeAssert(imported.Skipped.Count == 0, $"The import skipped {string.Join(", ", imported.Skipped.Select(skipped => skipped.Key))}");
            SmokeAssert(workspace.Settings.ConfirmDelete == confirmBefore, "The import did not put the changed setting back");
            applied = imported.Applied;

            undone = await workspace.UndoSettingsImportAsync();
            SmokeAssert(undone, "The import could not be undone");
            SmokeAssert(workspace.Settings.ConfirmDelete == !confirmBefore, "Undoing the import did not bring the change back");

            var refused = await workspace.ImportSettingsAsync("{ not a settings file", version);
            SmokeAssert(refused.Error is not null && refused.Applied == 0, "A damaged settings file was not refused");
        }
        finally
        {
            // As found, whatever happened above.
            await workspace.ImportSettingsAsync(found, version);
            await fileOps.SetSettingAsync(SettingsArchive.BackupKey, "");
            SyncFromWorkspace();
        }

        SmokeAssert(workspace.Settings.ConfirmDelete == confirmBefore, "The settings were not left as they were found");

        // The log detail: the file service takes the key the moment it is written. Put back at once.
        var levelBefore = await fileOps.GetSettingAsync(DiagnosticSettings.LogLevelKey) ?? "";
        try
        {
            await fileOps.SetSettingAsync(DiagnosticSettings.LogLevelKey, "info");
            SmokeAssert(await fileOps.GetSettingAsync(DiagnosticSettings.LogLevelKey) == "info", "The log detail was not stored");
        }
        finally
        {
            await fileOps.SetSettingAsync(DiagnosticSettings.LogLevelKey, levelBefore);
        }

        var report = DiagnosticReport.Build(new DiagnosticReportInput
        {
            When = DateTimeOffset.Now,
            AppVersion = version,
            UserProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UserName = Environment.UserName,
            Settings = (await fileOps.GetSettingsAsync(SettingsArchive.Keys, CancellationToken.None)).ToDictionary(pair => pair.Key, pair => pair.Value),
        });
        SmokeAssert(report.StartsWith("SumaFile diagnostic report", StringComparison.Ordinal), "The diagnostic report has no heading");

        results.Add(new
        {
            scenario = "settings-pages",
            pages,
            numberedNames = new { byValue, byCharacter, serviceSorted },
            settingsFile = new { exportedLength = exported.Length, applied, undone },
            startedWithoutPlugins = StartedWithoutPlugins,
        });
    }
}
#endif
