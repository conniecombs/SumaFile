#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using SimpleFile.Core;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeUiPolishAsync(string root, string sample, List<object> results)
    {
        var workspace = _session.Workspace!;
        if (!workspace.DualPaneEnabled) await workspace.ToggleDualPaneAsync();
        await workspace.NavigatePaneAsync(PaneId.Primary, sample);
        await workspace.NavigatePaneAsync(PaneId.Secondary, sample);
        workspace.SetFilterQuery(PaneId.Primary, "file-0000");
        workspace.SetFilterQuery(PaneId.Secondary, ".png");
        _session.SyncFromWorkspace();
        SmokeAssert(_panes.PrimaryPane.ContextBar.Visibility == Visibility.Visible && _panes.SecondaryPane.ContextBar.Visibility == Visibility.Visible,
            "Both panes must retain independent filter indicators");
        _navigation.SetOmnibarMode(OmnibarMode.Navigate, false);
        workspace.ActivatePane(PaneId.Secondary);
        _session.SyncFromWorkspace();
        SmokeAssert(_panes.PrimaryPane.ContextBar.Visibility == Visibility.Visible, "Switching panes or omnibar mode hid a filter");
        SmokeInvoke(_panes.PrimaryPane.ContextBar.ClearButton);
        await SmokeWaitAsync(() => workspace.FilterQueryFor(PaneId.Primary) == "", "clear filter button");
        SmokeAssert(workspace.FilterQueryFor(PaneId.Secondary) == ".png", "Clearing one pane changed the other filter");
        SmokeInvoke(_panes.SecondaryPane.ContextBar.ClearButton);
        await SmokeWaitAsync(() => workspace.FilterQueryFor(PaneId.Secondary) == "", "clear second filter");
        workspace.ActivatePane(PaneId.Primary);
        _searchUi.Search!.IsPathIndexedCheck = _ => false;
        _searchUi.Search.Query = "file-0000";
        await _searchUi.StartSearchAsync(PaneId.Primary);
        SmokeAssert(_searchUi.Search.IsActive && _panes.PrimaryPane.ContextBar.Visibility == Visibility.Visible, "Search has no persistent return banner");
        SmokeInvoke(_panes.PrimaryPane.ContextBar.ReturnButton);
        await SmokeWaitAsync(() => !_searchUi.Search.IsActive && _panes.PrimaryFiles.Count == workspace.Primary.Entries.Count, "return to folder button");
        results.Add(new { scenario = "pane-filter-search-controls", passed = true });

        workspace.Settings.PreviewVisible = true;
        workspace.Settings.PreviewPinned = false;
        workspace.Settings.PreviewAutoCollapse = true;
        _preview.ClearManualExpansion();
        _panes.PrimaryFileList.SelectedItem = null;
        _panes.PrimaryDetailsFileList.ClearSelection();
        workspace.SelectPath(null, PaneId.Primary);
        _preview.SettleEmptyPreview();
        // A single pane is roomy by construction (the policy only collapses a cramped dual-pane
        // layout), so this isolates the empty-selection rule from the runner's screen size.
        if (workspace.DualPaneEnabled) await workspace.ToggleDualPaneAsync();
        _layout.ApplyDualPaneLayout();
        await SmokeWaitAsync(() => _panes.SecondaryPaneRoot.Visibility == Visibility.Collapsed, "single pane for the empty preview");
        _preview.QueuePreviewFromSelection();
        // An empty selection no longer collapses the preview: it stays open with its empty state.
        SmokeAssert(_preview.PreviewPanel.Visibility == Visibility.Visible && _preview.PreviewRail.Visibility == Visibility.Collapsed,
            "Empty unpinned preview collapsed at a roomy width");
        await SmokeWaitAsync(() => _preview.PreviewSubtitle.Text == "Select a file", "preview empty state");
        // Only a cramped dual-pane layout collapses the unpinned preview to its rail.
        var roomySize = _window.AppWindow.Size;
        var roomyPreviewWidth = workspace.Settings.PreviewWidth;
        try
        {
            if (!workspace.DualPaneEnabled) await workspace.ToggleDualPaneAsync();
            _layout.ApplyDualPaneLayout();
            await SmokeWaitAsync(() => _panes.SecondaryPaneRoot.Visibility == Visibility.Visible, "dual pane for the cramped preview");
            var scale = _layout.RootGrid.XamlRoot.RasterizationScale;
            _window.AppWindow.Resize(new Windows.Graphics.SizeInt32((int)Math.Round(1000 * scale), roomySize.Height));
            workspace.Settings.PreviewWidth = UiSettings.PreviewMaxWidth;
            await Task.Delay(300);
            _preview.ApplyPreviewVisibility();
            SmokeAssert(PreviewLayoutPolicy.ShouldCollapse(workspace.Settings, false, true, _layout.ExplorerContentGrid.ActualWidth, false),
                "Smoke window did not become cramped");
            SmokeAssert(_preview.PreviewRail.Visibility == Visibility.Visible && _preview.PreviewPanel.Visibility == Visibility.Collapsed,
                "Cramped unpinned preview did not collapse to its rail");
            SmokeInvoke(_preview.PreviewRail);
            SmokeAssert(_preview.PreviewPanel.Visibility == Visibility.Visible, "Preview rail did not reopen the panel");
            var pin = SmokeDescendants<ToggleButton>(_preview.PreviewPanel).Single(button => button.Name == "PreviewPinButton");
            ((IToggleProvider)new ToggleButtonAutomationPeer(pin).GetPattern(PatternInterface.Toggle)).Toggle();
            await SmokeWaitAsync(() => workspace.Settings.PreviewPinned, "pin preview button");
            _preview.ClearManualExpansion();
            _preview.ApplyPreviewVisibility();
            SmokeAssert(_preview.PreviewPanel.Visibility == Visibility.Visible, "Pinned preview collapsed when cramped");
        }
        finally
        {
            workspace.Settings.PreviewWidth = roomyPreviewWidth;
            _window.AppWindow.Resize(roomySize);
        }
        await Task.Delay(300);
        _preview.ApplyPreviewVisibility();
        workspace.SetFilterQuery(PaneId.Primary, "file-0000");
        workspace.SetFileListView(PaneId.Primary, "details");
        workspace.SetFileListView(PaneId.Secondary, "details");
        _session.SyncFromWorkspace();
        await Task.Delay(200);
        await SmokeCheckListAsync(await SmokeDetailsListAsync(_panes.PrimaryDetailsFileList), false);
        await SmokeCheckListAsync(await SmokeDetailsListAsync(_panes.SecondaryDetailsFileList), false);
        await Task.Delay(350);
        SmokeAssert(_navigation.OmnibarHost.ActualWidth >= _navigation.OmnibarHost.MinWidth - 1, "Navigation squeezed the magic box below its minimum width");
        var navigation = _commands.PrimaryToolbarPanel;
        SmokeAssert(navigation.ActionsHost.Children.SequenceEqual(new UIElement[] { navigation.DualPaneToggleButton, navigation.ViewButton })
            && navigation.MoreButton.Visibility == Visibility.Collapsed, "Expected only Second pane and View beside the magic box");
        await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "workspace-polish.png"));
        workspace.SetFilterQuery(PaneId.Primary, "");
        workspace.Settings.PreviewVisible = false;
        _preview.ApplyPreviewVisibility();
        results.Add(new { scenario = "preview-collapse-expand-pin", passed = true });

        var incomingFolder = Path.Combine(root, "conflict-incoming");
        var existingFolder = Path.Combine(root, "conflict-existing");
        Directory.CreateDirectory(incomingFolder);
        Directory.CreateDirectory(existingFolder);
        var incoming = Path.Combine(incomingFolder, "report.txt");
        await File.WriteAllTextAsync(incoming, "incoming content");
        await File.WriteAllTextAsync(Path.Combine(existingFolder, "report.txt"), "existing");
        var comparisons = TransferConflictComparisonLoader.Load([incoming], existingFolder, ["report.txt"], CancellationToken.None);
        var conflict = new ConflictDialog { XamlRoot = _layout.RootGrid.XamlRoot };
        conflict.SetConflict(new(false, 1, existingFolder, null, ["report.txt"]));
        conflict.SetComparisons(comparisons);
        var dialogTask = DialogHost.ShowAsync(conflict);
        try
        {
            // Opened, or failed to: a dialog that could not open says why here, instead of as a capture of nothing below.
            await SmokeWaitAsync(() => conflict.IsLoaded || dialogTask.IsCompleted, "the conflict dialog to open");
            if (dialogTask.IsFaulted) await dialogTask;
            SmokeAssert(comparisons[0].KeepBothName == "report (1).txt", "Unexpected Keep both preview");
            await SmokeCaptureAsync(conflict, Path.Combine(root, "conflict-polish.png"));
            await SmokeGuideShotAsync("conflict", conflict, SmokeDialogCard(conflict), 24);
            var choices = SmokeDescendants<RadioButtons>(conflict).Single(group => group.Name == "ChoiceButtons");
            var keepBothIndex = choices.Items.IndexOf(choices.Items.OfType<TextBlock>()
                .Single(item => item.Text.StartsWith("Keep both", StringComparison.Ordinal)));
            SmokeAssert(keepBothIndex >= 0 && choices.SelectedIndex != keepBothIndex, "Keep both was the default conflict choice");
            choices.SelectedIndex = keepBothIndex;
            SmokeInvoke(SmokeDescendants<Button>(conflict).Single(button => button.Name == "PrimaryButton"));
        }
        finally { conflict.Hide(); }
        await dialogTask;
        SmokeAssert(conflict.Result == ConflictResolution.KeepBoth, "Keep both choice did not select its action");
        await workspace.FileOps!.CopyAsync([incoming], existingFolder, "keep-both");
        SmokeAssert(await File.ReadAllTextAsync(Path.Combine(existingFolder, comparisons[0].KeepBothName)) == "incoming content"
            && await File.ReadAllTextAsync(Path.Combine(existingFolder, "report.txt")) == "existing",
            "Keep both preview differed from the backend result or replaced the original file");

        // Two versions of a picture: each card shows its thumbnail, which arrives after the card.
        var picture = Convert.FromBase64String(SmokeOnePixelPng);
        await File.WriteAllBytesAsync(Path.Combine(incomingFolder, "photo.png"), picture);
        await File.WriteAllBytesAsync(Path.Combine(existingFolder, "photo.png"), picture);
        var pictures = TransferConflictComparisonLoader.Load(
            [Path.Combine(incomingFolder, "photo.png")], existingFolder, ["photo.png"], CancellationToken.None);
        SmokeAssert(pictures[0].Incoming.HasThumbnail && pictures[0].Existing.HasThumbnail && !comparisons[0].Incoming.HasThumbnail,
            "The conflict comparison names the wrong files as pictures");
        var pictureConflict = new ConflictDialog { XamlRoot = _layout.RootGrid.XamlRoot, ThumbnailLoader = _prompts.LoadConflictThumbnailAsync };
        pictureConflict.SetConflict(new(false, 1, existingFolder, null, ["photo.png"]));
        pictureConflict.SetComparisons(pictures);
        await SmokeWaitAsync(() => pictureConflict.ShownThumbnails == 2, "both cards of a picture conflict to show their thumbnails");
        // A text file's cards ask for none.
        pictureConflict.SetComparisons(comparisons);
        await Task.Delay(300);
        SmokeAssert(pictureConflict.ShownThumbnails == 0, "A text file's conflict cards show a thumbnail");

        // The two rules: the fourth and fifth choice of the prompt, and settled by the file service file by file.
        var ruleConflict = new ConflictDialog { XamlRoot = _layout.RootGrid.XamlRoot };
        ruleConflict.SetConflict(new(false, 1, existingFolder, null, ["report.txt"]));
        ruleConflict.SetComparisons(comparisons);
        var ruleTask = DialogHost.ShowAsync(ruleConflict);
        try
        {
            await SmokeWaitAsync(() => ruleConflict.IsLoaded || ruleTask.IsCompleted, "the conflict dialog to open for a rule");
            if (ruleTask.IsFaulted) await ruleTask;
            var ruleChoices = SmokeDescendants<RadioButtons>(ruleConflict).Single(group => group.Name == "ChoiceButtons");
            var moreRules = SmokeDescendants<Button>(ruleConflict).Single(button => button.Name == "MoreRules");
            SmokeAssert(ruleChoices.Items.Count == 3, "The initial prompt should offer Replace, Skip and Keep both");
            SmokeInvoke(moreRules);
            await SmokeWaitAsync(() => ruleChoices.Items.Count == 5, "the conditional replacement rules");
            var rules = ruleChoices.Items.OfType<RadioButton>().Select(item => item.Name).ToArray();
            SmokeAssert(ruleChoices.Items.Count == 5 && rules.SequenceEqual(["ReplaceChoice", "ReplaceIfNewerChoice", "ReplaceIfDifferentChoice"]),
                "The conflict prompt does not offer its five choices: " + string.Join(", ", rules));
            await SmokeWaitAsync(() =>
            {
                ruleConflict.UpdateLayout();
                var shown = SmokeDescendants<TextBlock>(ruleChoices)
                    .Where(text => text.IsLoaded && text.ActualHeight > 0)
                    .Select(text => text.Text).ToArray();
                return shown.Contains("Replace if the copied file is newer") && shown.Contains("Replace if the files are different");
            }, "both conditional rule labels to render after expanding More rules");
            SmokeAssert(ruleChoices.SelectedIndex == 1, "Skip is no longer the default conflict choice");
            ruleChoices.SelectedIndex = 3;
            SmokeInvoke(SmokeDescendants<Button>(ruleConflict).Single(button => button.Name == "PrimaryButton"));
        }
        finally { ruleConflict.Hide(); }
        await ruleTask;
        SmokeAssert(ruleConflict.Result == ConflictResolution.ReplaceIfNewer, $"The fourth choice gave {ruleConflict.Result}");
        // One incoming file is newer than the one that is there, the other older.
        var newerIncoming = Path.Combine(incomingFolder, "newer.txt");
        var olderIncoming = Path.Combine(incomingFolder, "older.txt");
        await File.WriteAllTextAsync(newerIncoming, "incoming");
        await File.WriteAllTextAsync(olderIncoming, "incoming");
        await File.WriteAllTextAsync(Path.Combine(existingFolder, "newer.txt"), "existing");
        await File.WriteAllTextAsync(Path.Combine(existingFolder, "older.txt"), "existing");
        File.SetLastWriteTimeUtc(Path.Combine(existingFolder, "newer.txt"), DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(olderIncoming, DateTime.UtcNow.AddDays(-1));
        await workspace.FileOps!.CopyAsync([newerIncoming, olderIncoming], existingFolder, TransferConflictActions.ReplaceOlder);
        SmokeAssert(await File.ReadAllTextAsync(Path.Combine(existingFolder, "newer.txt")) == "incoming",
            "\"Replace if newer\" kept a file that was older than the incoming one");
        SmokeAssert(await File.ReadAllTextAsync(Path.Combine(existingFolder, "older.txt")) == "existing",
            "\"Replace if newer\" replaced a file that was newer than the incoming one");
        await SmokeConflictPromptInAShortWindowAsync(root);
        results.Add(new { scenario = "conflict-comparison-dialog", rules = true, choicesInViewInAShortWindow = true, passed = true });

        var longName = "quarterly-financial-review-with-a-long-filename-that-must-wrap-and-keep-its-extension-visible.txt";
        var longPath = Path.Combine(incomingFolder, longName);
        await File.WriteAllTextAsync(longPath, "long name fixture");
        var rename = new AdvancedRenameDialog(
            [new SimpleFile.Ipc.FileEntry { Name = "report.txt", Path = incoming },
             new SimpleFile.Ipc.FileEntry { Name = longName, Path = longPath }], incomingFolder,
            (path, token) => _session.Backend!.ListDirectoryAsync(path, cancellationToken: token));
        var renameTask = rename.ShowAsync();
        try
        {
            await Task.Delay(500);
            var renameRoot = (FrameworkElement)rename.Content;
            var template = (CheckBox)renameRoot.FindName("TemplateEnabledCheck");
            await SmokeWaitAsync(() => rename.AllRows.Count == 2 && rename.AllRows.All(row => !row.Changed), "unchanged rename preview");
            template.IsChecked = true;
            ((TextBox)renameRoot.FindName("TemplatePatternBox")).Text = "duplicate";
            await SmokeWaitAsync(() => rename.AllRows.Count == 2 && rename.AllRows.All(row => row.Error is not null), "conflicting rename preview");
            SmokeAssert(!((Button)renameRoot.FindName("RenameButton")).IsEnabled, "Conflicting renames were allowed");
            ((TextBox)renameRoot.FindName("TemplatePatternBox")).Text = "{base}_reviewed";
            await SmokeWaitAsync(() => rename.RenameRequests.Length == 2, "rename preview update");
            var previewList = (ListView)renameRoot.FindName("PreviewList");
            await SmokeWaitAsync(() => previewList.ContainerFromIndex(0) is ListViewItem { ActualHeight: > 0 }
                && SmokeDescendants<TextBlock>(previewList).Any(text => text.Text.StartsWith("Ready ·", StringComparison.Ordinal)
                    && text.ActualHeight > 0), "visible rename preview row");
            await SmokeWaitAsync(() => SmokeDescendants<RenamePreviewName>(renameRoot).Count() == 4, "the rename Before/After columns");
            await Task.Delay(350);
            SmokeAssert(rename.ChangedRows[0].NewName == "report_reviewed.txt", "Rename preview lost the extension");
            SmokeAssert(SmokeDescendants<RenamePreviewName>(renameRoot).Count() == 4, "Rename Before/After columns were not rendered");
            var beforeName = SmokeDescendants<RenamePreviewName>(previewList).First(name => !name.ShowAfter);
            var afterName = SmokeDescendants<RenamePreviewName>(previewList).First(name => name.ShowAfter);
            var beforeHeader = (TextBlock)renameRoot.FindName("BeforeHeaderText");
            var afterHeader = (TextBlock)renameRoot.FindName("AfterHeaderText");
            double Left(FrameworkElement element) => element.TransformToVisual(renameRoot).TransformPoint(new Windows.Foundation.Point()).X;
            SmokeAssert(Math.Abs(Left(beforeHeader) - Left(beforeName)) <= 2 && Math.Abs(Left(afterHeader) - Left(afterName)) <= 2,
                "Rename column headers do not align with their names");
            await SmokeCaptureAsync(renameRoot, Path.Combine(root, "rename-polish.png"));
        }
        finally { rename.Close(); }
        await renameTask;
        results.Add(new { scenario = "rename-before-after-preview", passed = true });
    }

    /// <summary>
    /// The conflict prompt in a window that is too short for all of it, for two versions of a picture under long
    /// names: each card has a thumbnail beside its text, which leaves the path less width and more lines. The
    /// choices and "Do this for all remaining conflicts" must be above the buttons all the same. A dialog cuts
    /// off what does not fit, from its end, and the check box is the last thing in this one.
    /// </summary>
    private async Task SmokeConflictPromptInAShortWindowAsync(string root)
    {
        const string folder = "Pictures of one long summer holiday by the sea, sorted by day";
        const string name = "IMG_20260712_142233 - the harbour in the evening light.png";
        var incomingFolder = Path.Combine(root, "conflict-short", "incoming", folder);
        var existingFolder = Path.Combine(root, "conflict-short", "existing", folder);
        Directory.CreateDirectory(incomingFolder);
        Directory.CreateDirectory(existingFolder);
        var picture = Convert.FromBase64String(SmokeOnePixelPng);
        await File.WriteAllBytesAsync(Path.Combine(incomingFolder, name), picture);
        await File.WriteAllBytesAsync(Path.Combine(existingFolder, name), picture);
        var comparisons = TransferConflictComparisonLoader.Load(
            [Path.Combine(incomingFolder, name)], existingFolder, [name], CancellationToken.None);
        SmokeAssert(comparisons[0].Incoming.HasThumbnail && comparisons[0].Existing.HasThumbnail,
            "The two versions of a picture are not shown with their thumbnails");

        // 620 units: a laptop's 768 less its taskbar and the window's own frame, or a larger display that is scaled.
        var before = _window.AppWindow.Size;
        var scale = _layout.RootGrid.XamlRoot.RasterizationScale;
        _window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32(before.Width, (int)Math.Round(620 * scale)));
        await Task.Delay(300);
        var dialog = new ConflictDialog { XamlRoot = _layout.RootGrid.XamlRoot, ThumbnailLoader = _prompts.LoadConflictThumbnailAsync };
        dialog.SetConflict(new(false, 1, existingFolder, null, [name]));
        dialog.SetComparisons(comparisons);
        var shown = DialogHost.ShowAsync(dialog);
        try
        {
            await SmokeWaitAsync(() => dialog.IsLoaded || shown.IsCompleted, "the conflict dialog to open in a short window");
            if (shown.IsFaulted) await shown;
            await SmokeWaitAsync(() => dialog.ShownThumbnails == 2, "both thumbnails of a picture conflict in a short window");
            await Task.Delay(300);
            dialog.UpdateLayout();

            // Where each thing is within the dialog's card, which holds its title, its content and its buttons:
            // the choices, More rules… and the check box above the buttons, and nothing cut off.
            async Task CheckInViewAsync(string state, int fewest)
            {
                dialog.UpdateLayout();
                var card = SmokeDialogCard(dialog);
                global::Windows.Foundation.Rect Within(FrameworkElement element) => element.TransformToVisual(card)
                    .TransformBounds(new global::Windows.Foundation.Rect(0, 0, element.ActualWidth, element.ActualHeight));
                var buttons = Within(SmokeDescendants<Button>(dialog).Single(button => button.Name == "PrimaryButton"));
                var choices = SmokeDescendants<RadioButtons>(dialog).Single(group => group.Name == "ChoiceButtons");
                var forAll = SmokeDescendants<CheckBox>(dialog).Single(box => box.Name == "ApplyToAll");
                var moreRules = SmokeDescendants<Button>(dialog).Single(button => button.Name == "MoreRules");
                SmokeAssert(card.ActualHeight <= _layout.RootGrid.ActualHeight + 0.5,
                    $"The conflict dialog {state} is {card.ActualHeight:0} units tall in a window of {_layout.RootGrid.ActualHeight:0}");
                foreach (var (what, element) in new (string, FrameworkElement)[]
                         {
                             ("the choices", choices),
                             ("More rules", moreRules),
                             ("\"Do this for all remaining conflicts\"", forAll),
                         })
                {
                    var place = Within(element);
                    var (top, bottom) = (place.Y, place.Y + place.Height);
                    SmokeAssert(element.ActualHeight > 0 && top >= 0 && bottom <= buttons.Y + 0.5,
                        $"In a window {_layout.RootGrid.ActualHeight:0} units tall, {what} of the conflict prompt {state} is at {top:0} to {bottom:0} "
                        + $"of a dialog {card.ActualHeight:0} tall whose buttons begin at {buttons.Y:0}: it is cut off");
                }

                // The same by the rules every dialog is held to, which go by where the content is cut off and not
                // by where the buttons begin: the check box, each choice and each button, and nothing of them cut off.
                await SmokeHoldDialogAsync(dialog);
                var (cutOff, held) = SmokeDialogFindings(dialog);
                SmokeAssert(held >= fewest, $"Only {held} controls of the conflict prompt {state} were held to the rules for what a dialog shows");
                SmokeAssert(cutOff.Count == 0,
                    $"In a window {_layout.RootGrid.ActualHeight:0} units tall the conflict prompt {state} cuts off: " + string.Join("; ", cutOff));
            }

            RadioButtons Choices() => SmokeDescendants<RadioButtons>(dialog).Single(group => group.Name == "ChoiceButtons");
            Button MoreRules() => SmokeDescendants<Button>(dialog).Single(button => button.Name == "MoreRules");
            bool RulesShown()
            {
                dialog.UpdateLayout();
                return Choices().Items.Count == 5
                    && SmokeDescendants<RadioButton>(dialog).Any(choice => choice.Name == "ReplaceIfNewerChoice" && choice.ActualHeight > 0)
                    && SmokeDescendants<RadioButton>(dialog).Any(choice => choice.Name == "ReplaceIfDifferentChoice" && choice.ActualHeight > 0);
            }

            await CheckInViewAsync("with three choices", 5);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "conflict-short-polish.png"));

            // All five choices, once More rules… is pressed: the prompt is at its tallest.
            SmokeInvoke(MoreRules());
            await SmokeWaitAsync(RulesShown, "all five choices of the conflict prompt in a short window");
            await CheckInViewAsync("with all five choices", 7);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "conflict-short-expanded-polish.png"));

            // Hiding the rules again leaves no hidden rule chosen.
            Choices().SelectedIndex = 4;
            SmokeInvoke(MoreRules());
            await SmokeWaitAsync(() => Choices().Items.Count == 3, "the conflict prompt with three choices again");
            SmokeAssert(Choices().SelectedIndex == 1 && Equals(MoreRules().Content, "More rules…"),
                "Hiding the rules left a hidden rule selected");

            // The prompt reused for the next conflict, as a transfer reuses it, shows the rules again.
            ((CheckBox)dialog.FindName("ApplyToAll")).IsChecked = true;
            dialog.SetConflict(new(true, 1, existingFolder, null, [name]));
            dialog.SetComparisons(comparisons);
            SmokeAssert(!dialog.ApplyToAllChecked, "A new prompt retained a previous apply-to-all choice.");
            SmokeAssert(Choices().Items.Count == 3 && Choices().SelectedIndex == 1,
                "The reused conflict prompt does not start with three choices and Skip chosen");
            SmokeAssert(Microsoft.UI.Xaml.Automation.AutomationProperties.GetHelpText(MoreRules()).Contains("file being moved"),
                "The move conflict rule was not announced correctly.");
            SmokeInvoke(MoreRules());
            await SmokeWaitAsync(RulesShown, "the rules shown again after the prompt was reused");
            await CheckInViewAsync("reused, with all five choices", 7);
            var newerRule = Choices().Items.OfType<RadioButton>().Single(r => r.Name == "ReplaceIfNewerChoice");
            SmokeAssert(Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(newerRule) == "Replace if the file being moved is newer"
                && SmokeDescendants<TextBlock>(newerRule).Any(x => x.Text == "Replace if the file being moved is newer"),
                "A move conflict described a copy.");

            SmokeInvoke(SmokeDescendants<Button>(dialog).Single(button => button.Name == "CloseButton"));
        }
        finally
        {
            dialog.Hide();
            _window.AppWindow.Resize(before);
        }

        await shown;
        await Task.Delay(300);
    }

    private static void SmokeInvoke(Button button)
    {
        var peer = new ButtonAutomationPeer(button);
        ((IInvokeProvider)peer.GetPattern(PatternInterface.Invoke)).Invoke();
    }

    private static async Task SmokeCaptureAsync(FrameworkElement element, string path)
    {
        // A dialog that is still opening is not in the visual tree yet. RenderAsync refuses such an element with an
        // ArgumentException, and draws nothing for one without a size: wait until there is something to capture.
        var bitmap = new RenderTargetBitmap();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            element.UpdateLayout();
            try
            {
                await bitmap.RenderAsync(element);
                if (bitmap.PixelWidth > 0 && bitmap.PixelHeight > 0) break;
            }
            catch (ArgumentException) when (timer.Elapsed < TimeSpan.FromSeconds(30))
            {
            }
            if (timer.Elapsed >= TimeSpan.FromSeconds(30))
                throw new TimeoutException($"UI smoke timed out: nothing to capture for {Path.GetFileName(path)}");
            await Task.Delay(50);
        }
        var pixels = await bitmap.GetPixelsAsync();
        var bytes = new byte[pixels.Length];
        using (var reader = DataReader.FromBuffer(pixels)) reader.ReadBytes(bytes);
        await File.WriteAllBytesAsync(path, []);
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, bytes);
        await encoder.FlushAsync();
    }
}
#endif
