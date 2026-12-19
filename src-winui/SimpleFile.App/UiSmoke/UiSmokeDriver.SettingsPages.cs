#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeSettingsSearchAsync(SettingsWindow settings, FrameworkElement page, string root)
    {
        var navigation = (NavigationView)page.FindName("SettingsNavigation");
        var content = (Grid)page.FindName("SettingsContentGrid");
        var categories = navigation.MenuItems.OfType<NavigationViewItem>().ToArray();
        var seen = new HashSet<string>();
        foreach (var item in categories)
        {
            SmokeAssert(settings.SmokeShowPage((string)item.Tag), $"Missing category {item.Tag}.");
            var visible = content.Children.OfType<Panel>().Single(panel => panel.Visibility == Visibility.Visible);
            SmokeAssert(seen.Add(visible.Name), $"Two categories both show {visible.Name}.");
        }

        var viewport = (Grid)page.FindName("SettingsViewport");
        var search = (TextBox)page.FindName("SearchBox");
        var empty = (FrameworkElement)page.FindName("NoSettingsMatches");
        var clear = (Button)page.FindName("ClearSettingsSearchButton");
        var appearance = (FrameworkElement)page.FindName("AppearancePanel");
        var cache = (ToggleSwitch)page.FindName("EnableThumbnailCacheSwitch");
        var size = (Slider)page.FindName("CacheSizeSlider");
        var initial = cache.IsOn;
        var megabytes = size.Value;
        SmokeAssert(!string.IsNullOrWhiteSpace(AutomationProperties.GetName(size)), "The cache slider needs an accessible name.");

        // Search control labels, button text and combo box choices on other pages.
        var columns = (ComboBox)page.FindName("ColumnPresetComboBox");
        var choice = columns.Items.OfType<ComboBoxItem>().Single(option => Equals(option.Tag, "review"));
        var hidden = (ToggleSwitch)page.FindName("ShowHiddenSwitch");
        var export = (Button)page.FindName("ExportSettingsButton");
        foreach (var (text, control) in new (object, Control)[] { (choice.Content, columns), (hidden.Header, hidden), (export.Content, export) })
        {
            settings.SmokeSearch((string)text);
            await SmokeWaitAsync(() => ReferenceEquals(settings.SmokeFirstSearchMatch, control) && SmokeShown(control, page)
                && navigation.SelectedItem is NavigationViewItem { Visibility: Visibility.Visible }
                && categories.Any(item => item.Visibility == Visibility.Collapsed), $"find {control.Name} in Settings");
        }

        // Keep the query in place while the toggle changes. A stale target would
        // make Enter focus a hidden slider or take the user back to the switch.
        foreach (var enabled in new[] { !initial, initial })
        {
            settings.SmokeSearch("  maximum CACHE size  ");
            await SmokeWaitAsync(() => ReferenceEquals(settings.SmokeFirstSearchMatch, cache.IsOn ? size : cache),
                "initial target of a cache search");
            cache.IsOn = enabled;
            FrameworkElement target = enabled ? size : cache;
            await SmokeWaitAsync(() => ReferenceEquals(settings.SmokeFirstSearchMatch, target) && SmokeShown(target, page),
                "search to reveal the cache control");
            await SmokePressKeyAsync(search, SmokeVkEnter, "Settings search", settleFocus: true);
            await SmokeWaitAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(page.XamlRoot), target),
                "Enter to focus the matching control");
            search.Focus(FocusState.Keyboard);
            settings.SmokeSearch("coffee grinder");
            await SmokeWaitAsync(() => empty.Visibility == Visibility.Visible && SmokeShown(clear, page), "clear search after no matches");
            await SmokeDrainAsync(SmokeRemoteWait, turns: 2);
            var at = clear.TransformToVisual(viewport).TransformPoint(default);
            SmokeAssert(at.Y >= 0 && at.Y + clear.ActualHeight <= viewport.ActualHeight
                && at.X >= 0 && at.X + clear.ActualWidth <= viewport.ActualWidth,
                $"Clear search is outside the Settings viewport at {at}.");
            SmokeAssert(!settings.SmokeResetPageEnabled && settings.SmokeFirstSearchMatch is null,
                "An empty search could reset a hidden page or focus a stale result.");
            if (enabled == initial)
            {
                await SmokeCaptureAsync(page, Path.Combine(root, "settings-no-matches-polish.png"));
                SmokeInvoke(clear);
            }
            else await SmokePressKeyAsync(search, SmokeVkEscape, "Settings search", settleFocus: true);
            await SmokeWaitAsync(() => empty.Visibility == Visibility.Collapsed && SmokeShown(appearance, page)
                && settings.SmokeResetPageEnabled && categories.All(item => item.Visibility == Visibility.Visible),
                "clear search to restore Appearance and every category");
        }
        SmokeAssert(cache.IsOn == initial && size.Value == megabytes && !settings.HasUnsavedChanges,
            "Searching changed a setting.");
    }

    private async Task SmokeWrappedSettingsActionsAsync(FrameworkElement page)
    {
        var first = (Button)page.FindName("ExportSettingsButton");
        var row = (SettingsActionRow)first.Parent;
        var buttons = row.Children.OfType<Button>().ToArray();
        var width = row.Width;
        try
        {
            // Force one button per line using this display's actual font size.
            row.Width = Math.Ceiling(buttons.Max(button => button.ActualWidth)) + 1;
            await SmokeWaitAsync(() => row.ActualHeight >= buttons.Sum(button => button.ActualHeight),
                "narrow settings buttons to wrap");
            double bottom = 0;
            foreach (var button in buttons)
            {
                var at = button.TransformToVisual(row).TransformPoint(default);
                SmokeAssert(at.Y >= bottom && at.X + button.ActualWidth <= row.ActualWidth + 1,
                    $"Settings action {button.Name} overlaps or extends beyond its row.");
                bottom = at.Y + button.ActualHeight;
            }
        }
        finally { row.Width = width; }
    }

    private async Task SmokeDiagnosticReportAsync(string root, List<object> results)
    {
        var showing = _files.FileOperationDialogs.ShowSettingsAsync("Diagnostics");
        try
        {
            SettingsWindow? settings = null;
            await SmokeWaitAsync(() => (settings = _files.FileOperationDialogs.OpenSettingsWindow) is { IsShown: true }
                && settings.Content is FrameworkElement { IsLoaded: true }, "Diagnostics window");
            var page = (FrameworkElement)settings!.Content;
            SmokeAssert(settings.SmokeShowPage("Diagnostics"), "Diagnostics page was unavailable.");
            var save = (Button)page.FindName("SaveDiagnosticReportButton");
            var include = (CheckBox)page.FindName("IncludeDiagnosticLogs");
            await SmokeWaitAsync(() => save.IsEnabled && save.ActualWidth > 0, "diagnostic report command");
            SmokeAssert(include.IsChecked == false, "Logs should be opt-in for a new report.");
            foreach (var detailed in new[] { false, true })
            {
                include.IsChecked = detailed;
                SmokeInvoke(save);
                var review = await SmokeOpenDialogAsync(page.XamlRoot, "Review diagnostic report");
                var editor = SmokeDescendants<TextBox>(review).Single();
                SmokeAssert(editor.Text.StartsWith("SumaFile diagnostic report") && editor.Text.Contains("Windows")
                    && editor.Text.Contains("startup-timing.log") == detailed && !editor.IsReadOnly,
                    $"Report preview. Logs requested {detailed}, length {editor.Text.Length}, heading {editor.Text.StartsWith("SumaFile diagnostic report")}, "
                    + $"Windows {editor.Text.Contains("Windows")}, included logs {editor.Text.Contains("startup-timing.log")}, editable {!editor.IsReadOnly}.");
                if (!detailed) await SmokeCaptureAsync(review, Path.Combine(root, "report-review.png"));
                editor.Text = "";
                await SmokeWaitAsync(() => !review.IsPrimaryButtonEnabled, "empty diagnostic report blocked");
                editor.Text = "Edited summary";
                await SmokeWaitAsync(() => review.IsPrimaryButtonEnabled, "edited diagnostic report");
                review.Hide();
                await SmokeWaitAsync(() => save.IsEnabled && include.IsEnabled, "cancel preview before choosing an output file");
            }
            SmokeAssert(!settings.HasUnsavedChanges, "Reviewing diagnostics changed the active settings.");
            results.Add(new { scenario = "review-diagnostics", logsOptional = true, editable = true });
        }
        finally
        {
            _files.FileOperationDialogs.CloseSettingsWindow();
            await showing.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    /// <summary>
    /// The Settings pages for transfers, the file lists, the settings file and diagnostics, with the real file
    /// service: each page is shown and looked at for controls it cuts off, names with numbers are listed in both
    /// orders, a settings file is exported, imported and the import undone, and the log detail is written and put
    /// back. The settings are left as they were found.
    /// </summary>
    private async Task SmokeReviewSettingsAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace ?? throw new InvalidOperationException("Workspace unavailable");
        var fileOps = workspace.FileOps!;
        var original = workspace.Settings.ShowHidden;
        var confirm = workspace.Settings.ConfirmDelete;
        var initialTheme = workspace.Settings.Theme;
        var originalView = workspace.Settings.DefaultView;
        var previous = await fileOps.GetSettingAsync(SettingsArchive.BackupKey);
        var values = new Dictionary<string, string?>
        {
            ["showHidden"] = original ? "false" : "true",
            ["theme"] = initialTheme == "dark" ? "light" : "dark",
            ["confirmDelete"] = "false",
            ["readOnlineOnlyFiles"] = "true",
            ["defaultIconSize"] = "large",
            ["fileList.naturalSort"] = workspace.Settings.NaturalSort ? "true" : "false",
            ["defaultView"] = workspace.Settings.DefaultView == "list" ? "details" : "list",
        };
        var file = SettingsArchive.Write(values, SimpleFile.Ipc.Protocol.HostVersion, DateTimeOffset.Now);
        var showing = _files.FileOperationDialogs.ShowSettingsAsync("Backup");
        try
        {
            await SmokeWaitAsync(() => _files.FileOperationDialogs.OpenSettingsWindow is { IsShown: true, Content: FrameworkElement { IsLoaded: true } },
                "open settings for import review");
            var settings = _files.FileOperationDialogs.OpenSettingsWindow!;
            var page = (FrameworkElement)settings.Content;
            var undo = (Button)page.FindName("UndoImportButton");
            foreach (var cancel in new[] { true, false })
            {
                var applying = settings.ReviewAndApplySettingsAsync("Office workstation.json", file);
                var dialog = (SettingsImportDialog)await SmokeOpenDialogAsync(page.XamlRoot, "Review settings");
                try
                {
                    var list = (ListView)dialog.FindName("Changes");
                    var item = list.Items.Cast<SettingsChangeRow>().Single(row => row.Key == "showHidden");
                    SmokeAssert(dialog.SelectedKeys.Contains("showHidden") && !dialog.SelectedKeys.Contains("confirmDelete")
                        && !dialog.SelectedKeys.Contains("readOnlineOnlyFiles"), "Sensitive settings should require an explicit choice.");
                    await SmokeWaitAsync(() => list.ContainerFromItem(item) is ListViewItem { ActualHeight: > 0 }, "show the changed settings");
                    if (cancel)
                    {
                        await SmokeCaptureAsync(dialog, Path.Combine(root, "settings-review.png"));
                        var button = SmokeDescendants<Button>((ListViewItem)list.ContainerFromItem(item)).First(b => b.Content is "Details");
                        SmokeInvoke(button);
                        await SmokeWaitAsync(() => ((TextBox)dialog.FindName("After")).ActualWidth > 0 && !dialog.IsPrimaryButtonEnabled, "compare values");
                        SmokeAssert(((TextBox)dialog.FindName("Before")).Text == (original ? "true" : "false")
                            && ((TextBox)dialog.FindName("After")).Text == values["showHidden"], "Review presented the wrong values.");
                        await SmokeCaptureAsync(dialog, Path.Combine(root, "settings-values.png"));
                        SmokeInvoke((Button)dialog.FindName("Back"));
                        SmokeCloseDialog(dialog);
                    }
                    else
                    {
                        SmokeInvoke((Button)dialog.FindName("SelectAll"));
                        SmokeAssert(dialog.SelectedKeys.Length == list.Items.Count, "Select all omitted a change.");
                        SmokeInvoke((Button)dialog.FindName("ClearChoices"));
                        SmokeAssert(!dialog.IsPrimaryButtonEnabled, "An empty import was allowed.");
                        list.SelectedItems.Add(item);
                        list.SelectedItems.Add(list.Items.Cast<SettingsChangeRow>().Single(row => row.Key == "defaultView"));
                        await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled, "select two settings");
                        SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
                    }
                    await applying.WaitAsync(TimeSpan.FromSeconds(15));
                }
                finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
                SmokeAssert(workspace.Settings.ShowHidden == (cancel ? original : !original) && workspace.Settings.Theme == initialTheme
                    && workspace.Settings.ConfirmDelete == confirm, "The import did not respect the chosen scope.");
                if (cancel) SmokeAssert(await fileOps.GetSettingAsync(SettingsArchive.BackupKey) == previous, "Cancel replaced undo history.");
            }
            await SmokeWaitAsync(() => undo.IsEnabled && workspace.Settings.DefaultView == values["defaultView"],
                "enable undo after applying the selected settings");
            var laterView = UiSettings.ViewOptions.First(option => option.Id != originalView && option.Id != values["defaultView"]).Id;
            await fileOps.SetSettingAsync("defaultView", laterView);
            for (var pass = 0; pass < 3; pass++)
            {
                SmokeInvoke(undo);
                var restoring = (SettingsImportDialog)await SmokeOpenDialogAsync(page.XamlRoot, "Undo last import");
                try
                {
                    var choices = (ListView)restoring.FindName("Changes");
                    var edited = choices.Items.Cast<SettingsChangeRow>().Single(row => row.Key == "defaultView");
                    SmokeAssert(edited.Change.MatchesImport == false && edited.Change.Before == laterView
                        && edited.Change.After == originalView && !restoring.SelectedKeys.Contains(edited.Key),
                        "Restore did not protect the edit made after import.");
                    if (pass == 0)
                    {
                        await SmokeCaptureAsync(restoring, Path.Combine(root, "settings-restore.png"));
                        SmokeCloseDialog(restoring);
                    }
                    else
                    {
                        if (pass == 1)
                            SmokeAssert(restoring.SelectedKeys.SequenceEqual(["showHidden"]), "Wrong initial restore choices.");
                        else
                        {
                            SmokeAssert(choices.Items.Count == 1 && !restoring.IsPrimaryButtonEnabled, "Partial restore was not retained.");
                            choices.SelectedItems.Add(edited);
                        }
                        SmokeInvoke(SmokeDialogButton(restoring, "PrimaryButton"));
                    }
                    await SmokeWaitAsync(() => !restoring.IsLoaded, "close restore review");
                }
                finally { if (restoring.IsLoaded) SmokeCloseDialog(restoring); }

                if (pass < 2)
                {
                    await SmokeWaitAsync(() => undo.IsEnabled && !settings.HasUnsavedChanges, "remaining restore choices");
                    SmokeAssert(workspace.Settings.ShowHidden == (pass == 0 ? !original : original)
                        && await fileOps.GetSettingAsync("defaultView") == laterView, "A later edit or cancelled review was lost.");
                }
            }
            await SmokeWaitAsync(() => workspace.Settings.ShowHidden == original && workspace.Settings.DefaultView == originalView
                && !undo.IsEnabled && !settings.HasUnsavedChanges, "restore a later edit only after choosing it");
            SmokeAssert(!await SettingsArchive.CanUndoImportAsync(fileOps), "The consumed undo copy was still available.");
            results.Add(new { scenario = "settings-review", cancel = true, selective = true, undo = true });
            results.Add(new { scenario = "settings-restore", guarded = true, partial = true, cancelled = true });
        }
        finally
        {
            _files.FileOperationDialogs.CloseSettingsWindow();
            await showing.WaitAsync(TimeSpan.FromSeconds(10));
            if (previous != null) await fileOps.SetSettingAsync(SettingsArchive.BackupKey, previous);
        }
    }

    private async Task SmokeSettingsPagesAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace ?? throw new InvalidOperationException("The workspace is not available");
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

            _session.SyncFromWorkspace();
        }

        // Sizes and dates, as the lists write them once the choice is made.
        SmokeAssert(EntryPresentation.FormatFileSize(1_500_000UL, "decimal") == 1.5.ToString("0.0") + " MB", "A decimal size reads " + EntryPresentation.FormatFileSize(1_500_000UL, "decimal"));
        SmokeAssert(EntryPresentation.FormatModified("2026-12-09 14:30", "iso") == "2026-12-09 14:30", "A date written year first");

        // Every new page, shown as a click on its item shows it, and held for the look at its controls.
        var pages = new List<string>();
        var showing = _files.FileOperationDialogs.ShowSettingsAsync("Transfers");
        try
        {
            SettingsWindow? settings = null;
            await SmokeWaitAsync(
                () => (settings = _files.FileOperationDialogs.OpenSettingsWindow) is { IsShown: true }
                    && settings.Content is FrameworkElement { IsLoaded: true },
                "the Settings window on its Transfers page");
            var page = (FrameworkElement)settings!.Content;
            var versionText = $"Version {ReleaseText.DisplayVersion(version)}";
            await SmokeWaitAsync(
                () => page.FindName("AboutVersionText") is TextBlock about && about.Text == versionText
                    && page.FindName("CurrentVersionText") is TextBlock updates && updates.Text == versionText,
                $"About and Updates to show {versionText}");
            await SmokeWaitAsync(
                () => settings.SmokeTransferOptionsHost.Children.Count == 1
                    && settings.SmokeTransferOptionsHost.ActualHeight > 0,
                "the transfer options on the Transfers page");
            // The opening page shows Advanced options…; Mode is on the advanced page, which is shown only once the
            // button is pressed. That page, and its Engine tuning, are held to the same rules as the others.
            var host = settings.SmokeTransferOptionsHost;
            var timing = SmokeDescendants<TextBlock>(host).Single(text =>
                AutomationProperties.GetAutomationId(text) == "TransferDefaultsTiming");
            void CheckHelp(string id)
            {
                var box = SmokeDescendants<CheckBox>(host).Single(c => AutomationProperties.GetAutomationId(c) == id);
                var help = AutomationProperties.GetHelpText(box);
                SmokeAssert(!string.IsNullOrWhiteSpace(help) && SmokeShown(box, host)
                    && SmokeDescendants<TextBlock>(host).Any(text => text.Text == help && SmokeShown(text, host)),
                    $"Missing visible transfer help for {id}");
            }
            SmokeAssert(SmokeShown(timing, host), "Missing timing guidance on the main Transfers page");
            CheckHelp(nameof(TransferPolicy.RecycleReplaced));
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
            SmokeAssert(SmokeShown(timing, host), "Missing timing guidance on the advanced Transfers page");
            CheckHelp(nameof(TransferPolicy.FlushOnClose));
            CheckHelp(nameof(TransferPolicy.DirectIo));
            var (advancedCutOff, advancedHeld) = SmokeFindings(page, content: null);
            SmokeAssert(advancedHeld >= 12, $"Only {advancedHeld} controls of Settings > Transfers > Advanced options were held to the rules");
            SmokeAssert(advancedCutOff.Count == 0, "Settings > Transfers > Advanced options cuts off: " + string.Join("; ", advancedCutOff));
            var tuning = SmokeDescendants<Expander>(host).Single(expander => Equals(expander.Header, "Engine tuning"));
            tuning.IsExpanded = true;
            await SmokeWaitAsync(
                () => SmokeDescendants<NumberBox>(host).Any(box => Equals(box.Header, "Folder scanners") && SmokeShown(box, host)),
                "the engine tuning in Settings");
            await Task.Delay(400);
            CheckHelp(nameof(TransferPolicy.ServerSideCopy));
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
                if (tag == "Backup") await SmokeWrappedSettingsActionsAsync(page);
                pages.Add(tag);
            }

            SmokeAssert(!settings.HasUnsavedChanges, "Showing the pages changed a setting");
            await SmokeSettingsSearchAsync(settings, page, root);
        }
        finally
        {
            _files.FileOperationDialogs.CloseSettingsWindow();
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
            _session.SyncFromWorkspace();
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
            searchRecovery = true,
            actionsWrapped = true,
            pages,
            numberedNames = new { byValue, byCharacter, serviceSorted },
            settingsFile = new { exportedLength = exported.Length, applied, undone },
            startedWithoutPlugins = _pluginUi.StartedWithoutPlugins,
        });
    }
}
#endif
