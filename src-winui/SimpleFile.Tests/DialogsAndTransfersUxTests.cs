using System.Text.RegularExpressions;
using SimpleFile.Core;
using Xunit;
using static SimpleFile.Tests.UiAuditSprint3Tests;

namespace SimpleFile.Tests;

/// <summary>1.0.4 UX recommendations: dialogs, file operations and transfers (source-shape guards).</summary>
public class DialogsAndTransfersUxTests
{
    [Fact]
    public void ConflictDialog_IsARadioChoiceWithContinueAsTheDefault()
    {
        var xaml = Read("ConflictDialog.xaml");
        Assert.Contains("<RadioButtons", xaml);
        Assert.Contains("DefaultButton=\"Primary\"", xaml);
        Assert.Contains("PrimaryButtonText=\"Continue\"", xaml);
        Assert.Contains("CloseButtonText=\"Stop transfer\"", xaml);
        Assert.DoesNotContain("SecondaryButtonText", xaml);
        Assert.Contains("Replace the existing file", xaml);
        Assert.Contains("Skip this file", xaml);
        Assert.Contains("Replaced files cannot be undone.", xaml);
        Assert.Contains("Do this for all remaining conflicts", xaml);

        var code = Read("ConflictDialog.xaml.cs");
        Assert.Contains("TransferConflictPromptFormatter.Badges(", code);
        Assert.Contains("TransferConflictPromptFormatter.KeepBothLabel(", code);
    }

    [Fact]
    public void TransferConflictPrompt_MapsTheDialogResultAndAsksPerConflict()
    {
        var transfer = Read("MainWindow.Transfer.cs");
        Assert.DoesNotContain("ContentDialogResult.Primary => \"replace\"", transfer);
        Assert.DoesNotContain("ContentDialogResult.Secondary => \"skip\"", transfer);
        Assert.Contains("ConflictResolution.Replace => TransferConflictActions.Replace", transfer);
        Assert.Equal("replace", TransferConflictActions.Replace);

        var each = Slice(transfer, "private async Task<string?> PromptEachConflictAsync(", "private static bool TryGetPreDecidedAction(");
        Assert.Contains("reuse: dialog", each);
        Assert.Contains("session.TryGetSticky(", each);
    }

    [Fact]
    public void AdvancedRename_NoLongerAsksASecondTime()
    {
        foreach (var file in Directory.EnumerateFiles(Sprint2ShellTests.AppRoot(), "*.cs"))
        {
            Assert.DoesNotContain("ConfirmAdvancedRenameAsync", File.ReadAllText(file));
        }

        Assert.Contains("Renamed {requests.Length} items", Read("MainWindow.Transfer.cs"));
        var xaml = Read("AdvancedRenameDialog.xaml");
        Assert.Contains("Content=\"Tokens\"", xaml);
        Assert.DoesNotContain("{}{base} {ext} {name}", xaml);
    }

    [Fact]
    public void RecycleBinPrompt_IsOneHelperThatDefaultsToMove()
    {
        var dialogs = Read("FileOperationDialogService.cs");
        var helper = Slice(dialogs, "private async Task<bool> ConfirmRecycleAsync(string[] paths)", "private static string FormatItemCount(");
        Assert.Contains("DefaultButton = ContentDialogButton.Primary", helper);
        Assert.Contains("to the Recycle Bin?", helper);
        Assert.Single(Regex.Matches(dialogs, "Title = \"Move to Recycle Bin\""));

        var permanent = Slice(dialogs, "public async Task DeleteSelectedAsync()", "public void CloseSettingsWindow()");
        Assert.Contains("DefaultButton = ContentDialogButton.Close", permanent);
    }

    [Fact]
    public void TransfersWindow_ActivatesOnlyOnRequestAndHidesDetails()
    {
        var ops = Read("MainWindow.FileOperations.cs");
        var show = Slice(ops, "private void ShowTransferProgressWindow(bool activate = true)", "private void StartTransferProgress(");
        Assert.Contains("if (activate)", show);
        Assert.DoesNotContain("created ||", show);
        Assert.Contains("TimeSpan.FromSeconds(3)", ops);
        Assert.Contains("ShowTransferProgressWindow(activate: true)", ops);
        Assert.Contains("if (TryBeginInlineRename())", ops);

        var xaml = Read("TransferProgressWindow.xaml");
        Assert.Matches(new Regex("<Expander[^>]*Header=\"Details\"[^>]*IsExpanded=\"False\"", RegexOptions.Singleline), xaml);
    }

    [Fact]
    public void TransferOptions_UsePlainLabelsAndAdvancedExpander()
    {
        var options = Read("TransferOptionsDialog.cs");
        Assert.DoesNotContain("(--", options);
        // Settings shows the same form on its Transfers page, so there is one set of labels.
        Assert.Contains("internal sealed class TransferOptionsForm", options);
        Assert.Contains("new TransferOptionsForm(policy, backend, forOneTask: operation is not null, copyTask: operation?.Move == false)", options);
        Assert.DoesNotContain("ShowDefaultsAsync", options);
        Assert.Contains("Content = \"Advanced options…\"", options);
        Assert.Contains("Bandwidth limit (MiB/s)", options);
        Assert.Contains("Verify copied contents before finishing", options);
        Assert.Contains("Wait before retrying (seconds)", options);
        // The store applies the rule that a default never writes directly, for Settings and this dialog alike.
        Assert.DoesNotContain("with { Inplace = false }", options);
    }

    /// <summary>
    /// Whether a replaced file can be got back is a question for every user, so its switch is in the main
    /// part of the dialog, not under Advanced, and what it is set to is saved.
    /// </summary>
    [Fact]
    public void TransferOptions_OfferTheRecycleBinForReplacedFilesInTheMainPart()
    {
        var options = Read("TransferOptionsDialog.cs");
        Assert.Contains("Content = \"Send files that are replaced to the Recycle Bin\"", options);
        Assert.Contains("IsChecked = policy.RecycleReplaced", options);
        Assert.Contains("basic.Children.Add(recycleReplaced);", options);
        Assert.DoesNotContain("advanced.Children.Add(recycleReplaced);", options);
        Assert.Contains("advanced.Children.Add(verify);", options);
        Assert.Contains("basic.Children.Add(more);", options);
        Assert.Contains("advanced.Visibility = Visibility.Collapsed;", options);
        Assert.Contains("next = next with { RecycleReplaced = recycleReplaced.IsChecked != false }", options);
        // It says where it does not apply, so that a file gone for good is no surprise.
        Assert.Contains("A drive without a Recycle Bin", options);
    }

    /// <summary>
    /// Advanced holds what changes how a transfer behaves. The numbers that only tune the engine are one level
    /// further down, in a section that is closed when the dialog opens, and still saved like any other setting.
    /// </summary>
    [Fact]
    public void TransferOptions_KeepTheEngineTuningNumbersInAClosedSectionOfAdvanced()
    {
        var options = Read("TransferOptionsDialog.cs").ReplaceLineEndings("\n");
        var section = Slice(options, "var tuning = new StackPanel", "var content = new StackPanel");
        foreach (var number in new[] { "checkers", "maxBacklog", "bufferSize", "memory", "multiThreadCutoff", "multiThreadStreams" })
        {
            Assert.Contains($"tuning.Children.Add({number});", section);
            Assert.DoesNotContain($"advanced.Children.Add({number});", options);
        }

        foreach (var behaviour in new[] { "maxConcurrency", "orderBy", "compareBy", "inplace", "preallocate", "flushOnClose", "directIo", "lowLevelRetries", "highLevelRetries", "retryWait" })
        {
            Assert.Contains($"advanced.Children.Add({behaviour});", options);
        }

        Assert.Contains("Header = \"Engine tuning\"", section);
        Assert.Matches(new Regex("Header = \"Engine tuning\",\\s+IsExpanded = false,"), section);
        Assert.Contains("Content = tuning,", section);
        // Moved, not dropped: each number is still written back.
        foreach (var saved in new[] { "Checkers = scanners", "MaxBacklog = queued", "BufferSizeKib = buffer", "MemoryBudgetMb = budget", "MultiThreadCutoffMib = cutoff", "MultiThreadStreams = streams", "HighLevelRetries = rounds", "RetrySleepMs = waitMs" })
        {
            Assert.Contains(saved, options);
        }
    }

    /// <summary>
    /// In Custom each side of a transfer can have its own number of folder scanners. The two boxes sit below
    /// "Folder scanners" in the closed section, show only in Custom like "Files at once" (the automatic modes
    /// tune each side themselves), say that 0 means "as Folder scanners", and are saved.
    /// </summary>
    [Fact]
    public void TransferOptions_OfferFolderScannersForEachSideInCustomOnly()
    {
        var options = Read("TransferOptionsDialog.cs").ReplaceLineEndings("\n");
        Assert.Contains("Number(\"Folder scanners at the source (0 = as Folder scanners)\", policy.CheckersSource, 0, 64)", options);
        Assert.Contains("Number(\"Folder scanners at the destination (0 = as Folder scanners)\", policy.CheckersDestination, 0, 64)", options);

        var section = Slice(options, "var tuning = new StackPanel", "var content = new StackPanel");
        Assert.True(
            section.IndexOf("tuning.Children.Add(checkers);", StringComparison.Ordinal)
            < section.IndexOf("tuning.Children.Add(checkersSource);", StringComparison.Ordinal)
            && section.IndexOf("tuning.Children.Add(checkersSource);", StringComparison.Ordinal)
            < section.IndexOf("tuning.Children.Add(checkersDestination);", StringComparison.Ordinal)
            && section.IndexOf("tuning.Children.Add(checkersDestination);", StringComparison.Ordinal)
            < section.IndexOf("tuning.Children.Add(maxBacklog);", StringComparison.Ordinal),
            "the two boxes follow Folder scanners");

        var visibility = Slice(options, "void UpdateCustomVisibility()", "mode.SelectionChanged +=");
        foreach (var box in new[] { "filesAtOnce", "checkersSource", "checkersDestination" })
        {
            Assert.Contains($"{box}.Visibility = custom;", visibility);
        }

        Assert.Contains("if (Changed(checkersSource, policy.CheckersSource, out var atSource)) next = next with { CheckersSource = atSource };", options);
        Assert.Contains("if (Changed(checkersDestination, policy.CheckersDestination, out var atDestination)) next = next with { CheckersDestination = atDestination };", options);
    }

    /// <summary>
    /// "Bypass the Windows cache for large files" is a switch in Advanced that is off unless the user turns it
    /// on, with a line that says when it is worth turning on: whether it helps depends on the drives.
    /// </summary>
    [Fact]
    public void TransferOptions_OfferTheCacheBypassInAdvancedOffByDefault()
    {
        var options = Read("TransferOptionsDialog.cs").ReplaceLineEndings("\n");
        Assert.Contains("Content = \"Bypass the Windows cache for large files\"", options);
        Assert.Contains("IsChecked = policy.DirectIo,", options);
        Assert.Contains("next = next with { DirectIo = directIo.IsChecked == true }", options);
        // With the other switches about how a file is written, under Performance, above Engine tuning.
        int At(string text)
        {
            var at = options.IndexOf(text, StringComparison.Ordinal);
            Assert.True(at >= 0, text);
            return at;
        }
        Assert.True(At("advanced.Children.Add(preallocate);") < At("advanced.Children.Add(directIo);"));
        Assert.True(At("advanced.Children.Add(directIo);") < At("advanced.Children.Add(directIoNote);"));
        Assert.True(At("advanced.Children.Add(directIoNote);") < At("advanced.Children.Add(new Expander"));
        Assert.True(At("Heading(\"Recovery and compatibility\")") < At("advanced.Children.Add(flushOnClose);"));
        // The note names the size and says that the setting is not a general speed-up.
        var note = Slice(options, "var directIoNote = new TextBlock", "};");
        Assert.Contains("64 MiB", note);
        Assert.Contains("Off by default", note);
        Assert.False(new TransferPolicy().DirectIo);
    }

    /// <summary>
    /// The fourth way to tell two files apart was called "Always copy", which it never did: it compares the two
    /// files in full, like Checksum, without verifying each new copy. It says so now; what is stored is unchanged.
    /// </summary>
    [Fact]
    public void TransferOptions_NameTheFourthCheckModeForWhatItDoes()
    {
        var options = Read("TransferOptionsDialog.cs");
        Assert.DoesNotContain("\"Always copy\"", options);
        Assert.Contains("\"Contents, read in full\"", options);
        Assert.Contains("\"ignore_times\"", options);
        var picker = Slice(options, "var compareBy = new ComboBox", "};");
        Assert.DoesNotContain("\"Checksum\"", picker);
        Assert.Contains("VerifyContents = verifyContents", options);
    }

    /// <summary>
    /// The comparison picker saves the value at the place of the label chosen: each label is tied to the stored
    /// value it saves, and the read-back and the seed index the same array.
    /// </summary>
    [Fact]
    public void TransferOptions_PairEachComparisonLabelWithTheValueItSaves()
    {
        var options = Read("TransferOptionsDialog.cs").ReplaceLineEndings("\n");
        static string[] Quoted(string text) =>
            Regex.Matches(text, "\"([^\"]+)\"").Select(match => match.Groups[1].Value).ToArray();
        var values = Quoted(Slice(options, "string[] checkModes = [", "];"));
        var labels = Quoted(Slice(Slice(options, "var compareBy = new ComboBox", "};"), "ItemsSource = new[]", "}"));
        Assert.Equal(
            new[]
            {
                ("Size and modification time", "size_and_mod_time"),
                ("Size only", "size_only"),
                ("Contents, read in full", "ignore_times"),
            },
            labels.Zip(values).ToArray());
        Assert.Contains("checkModes[Math.Clamp(compareBy.SelectedIndex, 0, checkModes.Length - 1)]", options);
        Assert.Contains("Array.IndexOf(checkModes, policy.CheckMode == ChecksumMode ? \"ignore_times\" : policy.CheckMode)", options);
    }

    /// <summary>
    /// What Forget learned settings did is said beside the button, and read out: it used to be written to a line
    /// at the top of the page, out of view, over the description of the mode.
    /// </summary>
    [Fact]
    public void TransferOptions_SayWhatForgetDidBesideTheButton()
    {
        var options = Read("TransferOptionsDialog.cs").ReplaceLineEndings("\n");
        var handler = Slice(options, "forget.Click +=", "advanced.Children.Add(forget);");
        Assert.DoesNotContain("status.Text", handler);
        Assert.Contains("Remembered speeds cleared. Future transfers will measure again.", handler);
        Assert.Contains("Remembered speeds could not be cleared: ", handler);
        Assert.Matches(new Regex(@"advanced\.Children\.Add\(forget\);\s*advanced\.Children\.Add\(forgetResult\);"), options);
        Assert.Contains("AutomationLiveSetting.Polite", options);
        Assert.Contains("AutomationEvents.LiveRegionChanged", options);
    }

    /// <summary>
    /// The sections of the options are headings to a screen reader, and a keyboard user who presses Advanced
    /// options… or Back sees where the focus went.
    /// </summary>
    [Fact]
    public void TransferOptions_AnnounceHeadingsAndKeepKeyboardFocusVisible()
    {
        var options = Read("TransferOptionsDialog.cs");
        Assert.Contains("AutomationHeadingLevel.Level2", options);
        foreach (var heading in new[] { "Verification and comparison", "Performance", "Recovery and compatibility" })
        {
            Assert.Contains($"Heading(\"{heading}\")", options);
        }
        Assert.Single(Regex.Matches(options, "FontSize = 18"));
        Assert.Contains("ShowAdvanced(true, more.FocusState)", options);
        Assert.Contains("ShowAdvanced(false, back.FocusState)", options);
        Assert.DoesNotContain(".Focus(FocusState.Programmatic);", options);
    }

    /// <summary>
    /// The conflict prompt's rules are explained to a screen reader, and showing or hiding them is announced.
    /// </summary>
    [Fact]
    public void ConflictDialog_ExplainsTheRulesToScreenReaders()
    {
        var xaml = Read("ConflictDialog.xaml");
        Assert.Matches(new Regex("x:Name=\"ReplaceIfNewerChoice\"[^>]*AutomationProperties.HelpText=\"An existing file that is as new, or newer, is kept.\""), xaml);
        Assert.Matches(new Regex("x:Name=\"ReplaceIfDifferentChoice\"[^>]*AutomationProperties.HelpText=\"A file that is the same at both ends is skipped. In a move it stays where it is.\""), xaml);
        var code = Read("ConflictDialog.xaml.cs").ReplaceLineEndings("\n");
        Assert.Contains("SetHelpText(ReplaceChoice, ReplaceConsequence.Text)", code);
        Assert.Contains("SetHelpText(MoreRules", code);
        Assert.Contains("RaiseNotificationEvent(", Slice(code, "private void MoreRules_Click(", "\n    }\n"));
    }

    /// <summary>
    /// The share warning of a Replace is shown for any network destination, a server-named one too.
    /// </summary>
    [Fact]
    public void ConflictDialog_NamesTheShareForAnyNetworkDestination()
    {
        var code = Read("ConflictDialog.xaml.cs");
        Assert.Contains("TransferConflictPromptFormatter.ReplaceConsequence(context.Destination)", code);
        Assert.DoesNotContain("new DriveInfo(", code);
    }

    [Fact]
    public void DuplicateChecker_UsesThemedButtonAndAdvancedExpander()
    {
        var xaml = Read("DuplicateCheckerDialog.xaml");
        Assert.DoesNotContain("#AA0000", xaml);
        Assert.DoesNotContain("Keep first", xaml);
        Assert.Contains("Keep the copies in", xaml);
        Assert.Contains("Move to the Recycle Bin", xaml);
        Assert.Matches(new Regex("x:Name=\"ApplyButton\"[^>]*Style=\"\\{StaticResource AccentButtonStyle\\}\""), xaml);
        var advanced = Slice(xaml, "Header=\"Advanced\"", "</Expander>");
        Assert.Contains("PartialHashInput", advanced);
        Assert.Contains("NetworkModeBox", advanced);
        Assert.Contains("UseCacheCheck", advanced);
    }

    /// <summary>
    /// The results needed the window stretched to show each group's buttons: a list row was as wide as its contents,
    /// and a group's line held three buttons, one of them "Keep the copy in the current folder". Rows now fit the
    /// list, their text is shortened, and the actions are in menus: the toolbar's, and a right-click on a row.
    /// </summary>
    [Fact]
    public void DuplicateChecker_RowsFitTheListAndTheirActionsAreInMenus()
    {
        var xaml = Read("DuplicateCheckerDialog.xaml");
        var list = Slice(xaml, "x:Name=\"GroupsList\"", "</ListView>");
        Assert.Contains("<Setter Property=\"HorizontalContentAlignment\" Value=\"Stretch\" />", list);
        Assert.Contains("ItemTemplateSelector=\"{StaticResource RowTemplateSelector}\"", list);
        foreach (var key in new[] { "GroupRowTemplate", "FileRowTemplate" })
        {
            var template = Slice(xaml, $"x:Key=\"{key}\"", "</DataTemplate>");
            Assert.DoesNotContain("<Button", template);
            Assert.Contains("ContextRequested=", template);
            Assert.Contains("TextTrimming=\"CharacterEllipsis\"", template);
        }

        Assert.Contains("DoubleTapped=\"FileRow_DoubleTapped\"", Slice(xaml, "x:Key=\"FileRowTemplate\"", "</DataTemplate>"));
        // The selection rules and the folders to protect are menus.
        Assert.Contains("<DropDownButton x:Name=\"SelectMenuButton\"", xaml);
        Assert.Contains("<DropDownButton x:Name=\"ProtectMenuButton\"", xaml);
        Assert.DoesNotContain("MinWidth=\"720\"", xaml);
        // The window opens at the size it was closed at, and keeps it for the next time.
        var code = Read("DuplicateCheckerDialog.xaml.cs");
        Assert.Contains("SecondaryWindowChrome.Resize(this, (int)options.WindowWidth, (int)options.WindowHeight);", code);
        Assert.Contains("_options.WindowWidth = AppWindow.Size.Width / scale;", code);
    }

    [Fact]
    public void LargeFilesDialog_OffersRowActionsAndTheDuplicateFinder()
    {
        var xaml = Read("DiskCleanupDialog.xaml");
        Assert.Contains("Title=\"Large files and duplicates\"", xaml);
        Assert.Contains("Open Duplicate Finder for this folder", xaml);
        Assert.Contains("AutomationProperties.Name=\"Reveal in folder\"", xaml);
        Assert.Contains("AutomationProperties.Name=\"Move to Recycle Bin\"", xaml);

        var code = Read("DiskCleanupDialog.xaml.cs");
        Assert.Contains("Showing first {shown:N0} of {total:N0} {noun}", code);
        Assert.DoesNotContain("Analyze Cleanup", code);

        var dialogs = Read("FileOperationDialogService.cs");
        var cleanup = Slice(dialogs, "public async Task ShowDiskCleanupAsync()", "public async Task SetColorLabelAsync()");
        Assert.Contains("workspace.TrashSelectedAsync(trash", cleanup);
        Assert.Contains("ConfirmRecycleAsync(trash)", cleanup);
        Assert.Contains("ShowDuplicateCheckerAsync(path)", cleanup);
    }

    [Fact]
    public void SecondaryWindows_GetEscapeAndCtrlEnterAccelerators()
    {
        var chrome = Read("SecondaryWindowChrome.cs");
        Assert.Contains("Action? cancel = null", chrome);
        Assert.Contains("Action? primary = null", chrome);
        Assert.Contains("VirtualKey.Escape", chrome);
        Assert.Contains("VirtualKey.Enter, VirtualKeyModifiers.Control", chrome);

        // A popup open inside the window (ContentDialog, flyout, ComboBox dropdown) owns
        // Escape and Ctrl+Enter; the window must not close or submit underneath it.
        var invoked = Slice(chrome, "accelerator.Invoked += (_, args) =>", "root.KeyboardAccelerators.Add(accelerator);");
        Assert.Contains("if (HasOpenPopup(root))", invoked);
        Assert.True(invoked.IndexOf("if (HasOpenPopup(root))", StringComparison.Ordinal)
            < invoked.IndexOf("args.Handled = true;", StringComparison.Ordinal), "The popup guard must run before the key is claimed.");
        Assert.Contains("VisualTreeHelper.GetOpenPopupsForXamlRoot(xamlRoot)", chrome);

        foreach (var window in new[] { "AdvancedRenameDialog.xaml.cs", "DuplicateCheckerDialog.xaml.cs", "TransferProgressWindow.xaml.cs" })
        {
            Assert.Contains("cancel:", Read(window));
        }
    }

    [Fact]
    public void Undo_IsSurfacedAfterTransfers()
    {
        var transfer = Read("MainWindow.Transfer.cs");
        var undo = Slice(transfer, "private async Task UndoLastAsync()", "private async Task RedoLastAsync()");
        Assert.Contains("Nothing to undo: a transfer that was allowed to replace files is not recorded for Undo", undo);
        Assert.Contains("$\"Undid: {description}\"", undo);
        Assert.True(
            undo.IndexOf("NextUndoDescription", StringComparison.Ordinal) < undo.IndexOf("Undo.UndoAsync(", StringComparison.Ordinal),
            "the description must be captured before undoing");

        Assert.Contains("$\"Undo: {nextUndo}\"", Read("MainWindow.InspectionDialogs.cs"));
        var statusCenter = Read("MainWindow.StatusCenter.cs");
        Assert.Contains("MessageBar.ActionButton = undo;", statusCenter);
        Assert.Contains("<ProgressBar", statusCenter);
        Assert.Contains("Operation.ProgressPercent", statusCenter);
    }

    [Fact]
    public void ConflictDialog_ShowsAPictureOfEachSideOfAPictureConflict()
    {
        Assert.True(new SimpleFile.Core.ConflictFileSnapshot(@"C:\Photos\IMG_0001.JPG", "File", 10, null).HasThumbnail);
        Assert.True(new SimpleFile.Core.ConflictFileSnapshot(@"C:\Photos\scan.webp", "File", 10, null).HasThumbnail);
        Assert.False(new SimpleFile.Core.ConflictFileSnapshot(@"C:\Docs\report.txt", "File", 10, null).HasThumbnail);
        Assert.False(new SimpleFile.Core.ConflictFileSnapshot(@"C:\Docs\no-extension", "File", 10, null).HasThumbnail);
        // A folder named like a picture, and a link to one, are not read as pictures.
        Assert.False(new SimpleFile.Core.ConflictFileSnapshot(@"C:\Photos\album.png", "Folder", null, null).HasThumbnail);
        Assert.False(new SimpleFile.Core.ConflictFileSnapshot(@"C:\Photos\link.png", "Link", null, null).HasThumbnail);

        var dialog = Read("ConflictDialog.xaml.cs");
        var card = Slice(dialog, "private FrameworkElement FileCard(", "private const double ThumbnailSize");
        // No loader, or not a picture: the card is its text, as before.
        Assert.Contains("if (ThumbnailLoader is not { } load || !file.HasThumbnail)", card);
        Assert.Contains("Visibility = Visibility.Collapsed,", card);
        Assert.Contains("_ = ShowThumbnailAsync(frame, picture, file.Path, load, token);", card);
        var show = Slice(dialog, "private async Task ShowThumbnailAsync(", "private static StackPanel FileDetails(");
        Assert.Contains("catch (Exception)", show);
        Assert.Contains("if (source is null || token.IsCancellationRequested)", show);
        // The reads of one prompt end when the next is set and when the dialog closes.
        Assert.Contains("_thumbnails?.Cancel();", Slice(dialog, "public void SetComparisons(", "private FrameworkElement FileCard("));
        Assert.Contains("Closed += (_, _) => _thumbnails?.Cancel();", dialog);
        Assert.Contains("dialog.ThumbnailLoader ??= LoadConflictThumbnailAsync;", Read("MainWindow.Transfer.cs"));
    }

    [Fact]
    public void QuickLook_IsALightboxAndFoldersOpenProperties()
    {
        var inspection = Read("MainWindow.InspectionDialogs.cs");
        var quickLook = Slice(inspection, "private async Task ShowQuickLookAsync()", "private static async Task<bool> TryAddQuickLookImageAsync(");
        Assert.DoesNotContain("GetFolderMetricsAsync", quickLook);
        Assert.DoesNotContain("GetFileMetadataAsync", quickLook);
        Assert.Contains("await ShowPropertiesAsync();", quickLook);
        Assert.Contains("VirtualKey.Left", quickLook);
        Assert.Contains("VirtualKey.Right", quickLook);
        Assert.Contains("VirtualKey.Space", quickLook);
        // The header is the name, with the item's place among the pane's rows beside it.
        Assert.Contains("Title = QuickLookTitle(row.Name, PositionOf(row))", quickLook);
        Assert.Contains("dialog.Title = QuickLookTitle(current.Name, QuickLookText.Position(nextIndex, rows.Count));", quickLook);
        Assert.Contains("QuickLookText.Position(index, rows.Count)", quickLook);
        // An image zooms from the keyboard; the view that zooms is found through the body being shown.
        Assert.Contains("image.ChangeView(null, null, (float)QuickLookZoom.Step(image.ZoomFactor, delta));", quickLook);
        // The lightbox takes its keys before whatever has the focus inside it, so a text file's caret does not
        // keep Left and Right for itself; a key with Ctrl or Alt is not the lightbox's.
        Assert.Contains("dialog.PreviewKeyDown += (_, e) =>", quickLook);
        Assert.Contains("if (IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.Menu))", quickLook);
        Assert.Contains("VirtualKey.Add or (VirtualKey)187 => Zoom(1),", quickLook);
        Assert.Contains("VirtualKey.Subtract or (VirtualKey)189 => Zoom(-1),", quickLook);
        Assert.Contains("VirtualKey.Number0 or VirtualKey.NumberPad0 => Zoom(0),", quickLook);
        Assert.Contains("ZoomMode = ZoomMode.Enabled", inspection);
        Assert.Contains("body.Tag = view;", inspection);
        // A text file that can be rendered gets the pane's Source | Rendered choice, and opens in the pane's mode.
        Assert.Contains("if (PreviewCapabilities.CanRenderAsHtml(row.Path, preview))", quickLook);
        Assert.Contains("rendered: workspace?.Settings.PreviewRenderHtml == true", quickLook);
        Assert.Contains("PreviewPresenter.CreateQuickLookHtmlView(", quickLook);

        // The rendered view is locked down as the pane's is: no script, and no navigation away from the document.
        var html = Read("PreviewPresenter.Html.cs");
        var view = Slice(html, "internal static Microsoft.UI.Xaml.Controls.WebView2 CreateQuickLookHtmlView(", "private static bool IsAllowedPreviewNavigation(");
        Assert.Contains("LockDownPreviewWebView(core);", view);
        Assert.Contains("core.Settings.IsScriptEnabled = false;", view);
        Assert.Contains("if (!IsAllowedPreviewNavigation(args.Uri, null))", view);
        Assert.Contains("core.NewWindowRequested += OnPreviewWebViewNewWindowRequested;", view);
        Assert.True(view.IndexOf("LockDownPreviewWebView(core);", StringComparison.Ordinal) < view.IndexOf("view.NavigateToString(html);", StringComparison.Ordinal));
        Assert.Contains("view.Close();", view);
        Assert.Contains("QuickLookTextBudget = 2_000_000", inspection);
    }

    [Fact]
    public void LabelPicker_UsesLabelWordingAndPreselects()
    {
        var xaml = Read("TagPickerDialog.xaml");
        Assert.Contains("Title=\"Choose a label\"", xaml);
        Assert.Contains("None (remove label)", xaml);
        Assert.Contains("DefaultButton=\"Primary\"", xaml);

        var dialogs = Read("FileOperationDialogService.cs");
        Assert.Contains("dialog.SetTags(workspace.AllTags.ToArray(), currentLabels.Length == 1 ? currentLabels[0] : null);", dialogs);
    }

    // Review fix: a transfer's Undo buttons must never undo a later rename or delete.
    [Fact]
    public void TransferUndo_RunsOnlyWhileItsOwnEntryIsNewest()
    {
        var statusCenter = Read("MainWindow.StatusCenter.cs");
        Assert.Contains("ReferenceEquals(entries[^1], entry)", statusCenter);
        Assert.Contains("_undoableTransferEntry = undo.Entries is { Count: > 0 } entries ? entries[^1] : null;", statusCenter);

        var guarded = Slice(statusCenter, "private async Task UndoTransferIfCurrentAsync()", "/// <summary>Completion receipt");
        Assert.True(
            guarded.IndexOf("IsTransferUndoCurrent()", StringComparison.Ordinal) < guarded.IndexOf("UndoLastAsync", StringComparison.Ordinal),
            "the newest-entry check must run before undoing");
        var buttons = Slice(statusCenter, "private async void UndoFromStatusCenter()", "/// <summary>")
            + Slice(statusCenter, "private void ShowUndoReceipt(", "_undoReceiptMessage = receipt;");
        Assert.DoesNotContain("UndoLastAsync", buttons);
        Assert.Contains("UndoTransferIfCurrentAsync()", buttons);
        Assert.Contains("&& IsTransferUndoCurrent();", Slice(statusCenter, "private bool IsTransferUndoable(", "private bool IsTransferUndoCurrent()"));
        Assert.Contains("MarkTransferUndoable(operation, workspace.Undo);", Read("MainWindow.Transfer.cs"));
    }

    // The rule above relies on Entries running oldest to newest.
    [Fact]
    public void UndoStackEntries_EndWithTheNewestEntry()
    {
        var undo = new SimpleFile.Core.UndoStack();
        static SimpleFile.Core.UndoEntry Entry(string name) => new()
        {
            Description = name,
            Undo = _ => Task.CompletedTask,
            Redo = _ => Task.CompletedTask,
        };
        var transfer = Entry("Copy 2 item(s)");
        undo.Push(transfer);
        Assert.Same(transfer, undo.Entries[^1]);

        undo.Push(Entry("Rename 1 item"));
        Assert.NotSame(transfer, undo.Entries[^1]);
        Assert.Same(transfer, undo.Entries[0]);
    }

    [Fact]
    public void CrossPaneTransfer_WithoutDualPaneUsesTheStatusBar()
    {
        var transfer = Read("MainWindow.Transfer.cs");
        var method = Slice(transfer, "private async Task CopyOrMoveToOtherPaneAsync(bool move)", "private async Task PromptPackIntoFolderAsync()");
        Assert.DoesNotContain("ShowMessage(", method);
        Assert.Contains("SetStatusText(", method);
        Assert.DoesNotContain("side menu", transfer, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CrossPaneTransfer_NamesItsDestinationPaneBeforeTheTransferRuns()
    {
        var method = Slice(Read("MainWindow.Transfer.cs"), "private async Task CopyOrMoveToOtherPaneAsync(bool move)", "private async Task PromptPackIntoFolderAsync()");
        var transfer = method.IndexOf("await TransferWithConflictAsync(", StringComparison.Ordinal);
        var named = method.IndexOf("var destinationPane = workspace.OtherPane().Id;", StringComparison.Ordinal);
        Assert.True(named >= 0 && named < transfer, "the destination pane must be captured before the transfer is awaited");
        // After the await, neither the window's workspace field nor "the other pane" is asked again.
        var after = method[transfer..];
        Assert.DoesNotContain("OtherPane()", after);
        Assert.DoesNotContain("_workspace.NavigatePaneAsync", after);
        // A selection in the folder both panes show is refused before anything is transferred.
        var refused = method.IndexOf("PathRules.AllLieDirectlyIn(paths, destination)", StringComparison.Ordinal);
        Assert.True(refused >= 0 && refused < transfer);
    }

    /// <summary>
    /// The window code cannot run in a test, so this reads it. After a pass the file service stopped (a full
    /// destination): the prompt about the failed file says how many selected items were never started, the
    /// message after Skip gives the reason the pass was stopped (not a conflict it happened to report first),
    /// and the row keeps that reason.
    /// </summary>
    [Fact]
    public void AStoppedPassIsExplainedInThePromptAndInTheRow()
    {
        var transfer = Read("MainWindow.Transfer.cs").ReplaceLineEndings("\n");
        // The file that met the stop is pending too, but it was started.
        Assert.Contains("TransferRetryPlan.NotStarted(exception.Outcome.Pending, failures), exception.Outcome.KeptFiles);", transfer);
        Assert.Contains("await PromptRetryFailedTransfersAsync(errors, move, notStarted, kept ?? [], cancellationToken);", transfer);
        var prompt = Slice(transfer, "private async Task<bool?> PromptRetryFailedTransfersAsync(", "\n    }\n");
        Assert.Contains("if (TransferRetryPlan.NotStartedLine(notStarted, move) is { } left)", prompt);

        Assert.Contains("var stopped = TransferRetryPlan.StopReason(failures);", transfer);
        Assert.Contains("TransferFailureText.Describe(stopped.Kind, stopped.Error, stopped.Source, move);", transfer);
        Assert.Contains("operation.SetErrorMessage(reason);", transfer);
        Assert.DoesNotContain("failures[0].Kind", transfer);
    }

    /// <summary>
    /// The summary of a Replace the Recycle Bin stopped names the setting that turns that off, and where it is: as
    /// the Options dialog shows it, in Settings, and in the task's Options in the Transfers window.
    /// </summary>
    [Fact]
    public void TheBinRefusalNamesTheSettingAsTheUiShowsIt()
    {
        Assert.Contains($"Content = \"{TransferFailureText.RecycleReplacedSetting}\"", Read("TransferOptionsDialog.cs"));
        Assert.Contains("<NavigationViewItem Content=\"Transfers\" Tag=\"Transfers\" />", Read("SettingsWindow.xaml"));
        Assert.Contains("Content=\"Options\" Click=\"OnTaskOptionsClicked\"", Read("TransferProgressWindow.xaml"));
        Assert.Contains("that file is not replaced and the old one is kept; turn this off to replace it.", Read("TransferOptionsDialog.cs"));
    }

    /// <summary>
    /// A copy keeps its source whatever happens, so the summaries are told whether the transfer is a move: only a
    /// move says that the original was kept. A retry row shows the raw details under the summaries whose way
    /// forward is in them.
    /// </summary>
    [Fact]
    public void FailureSummariesAreToldWhetherTheTransferIsAMove()
    {
        var transfer = Read("MainWindow.Transfer.cs").ReplaceLineEndings("\n");
        Assert.Contains("TransferFailureText.Describe(null, exception.Message, null, move);", transfer);
        Assert.Contains("TransferFailureText.Describe(failure.Kind, failure.Error, failure.Source, move);", transfer);
        var prompt = Slice(transfer, "private async Task<bool?> PromptRetryFailedTransfersAsync(", "\n    }\n");
        Assert.Contains("TransferFailureText.ShowsDetailsInRow(summary)", prompt);
        Assert.DoesNotContain("summary.StartsWith(\"The original was kept\"", prompt);
    }

    /// <summary>
    /// The check before a transfer is not waited for without end: a share that is half offline can hold the
    /// service's answer, and the row would sit at "Starting transfer". After the limit the transfer starts.
    /// </summary>
    [Fact]
    public void TheCheckBeforeATransferHasATimeLimit()
    {
        var transfer = Read("MainWindow.Transfer.cs").ReplaceLineEndings("\n");
        var check = Slice(transfer, "private async Task<bool> ConfirmPreflightAsync(", "\n    }\n");
        Assert.Contains(".WaitAsync(TransferPreflightText.AnswerWithin, cancellationToken);", check);
        // A timeout is no cancellation: it lands in the catch that starts the transfer.
        Assert.Matches(new Regex(@"catch \(Exception\)\s+\{\s+// A file service that cannot be asked[^\n]*\n\s+return true;"), check);
        Assert.Equal(TimeSpan.FromSeconds(5), TransferPreflightText.AnswerWithin);
        // One summary for the method, not two: the one of the prompt had been left on top of it.
        Assert.DoesNotContain("null = cancel the operation.</summary>\n    /// <summary>\n    /// Asks the file service", transfer);
    }

    /// <summary>
    /// Between two passes the row's Pause button is off: the window says when a pass has ended, whatever way it
    /// ended, before it asks the user about what failed.
    /// </summary>
    [Fact]
    public void TheWindowSaysWhenAPassHasEnded()
    {
        var transfer = Read("MainWindow.Transfer.cs").ReplaceLineEndings("\n");
        Assert.Matches(new Regex(@"finally\s+\{\s+(//[^\n]*\n\s+)*operation\.PassEnded\(\);\s+\}"), transfer);
    }

    /// <summary>
    /// "Let a file server copy between its own folders" is a switch that is on unless the user turns it off. It
    /// sits with the engine's numbers, in the section that is closed when the dialog opens: it is there for a
    /// server that copies wrongly, not for everyday use.
    /// </summary>
    [Fact]
    public void TransferOptions_KeepTheServerSideCopySwitchInEngineTuning()
    {
        var options = Read("TransferOptionsDialog.cs").ReplaceLineEndings("\n");
        var section = Slice(options, "var tuning = new StackPanel", "var content = new StackPanel");
        Assert.Contains("Content = \"Let a file server copy between its own folders\"", options);
        Assert.Contains("IsChecked = policy.ServerSideCopy,", options);
        Assert.Contains("tuning.Children.Add(serverSideCopy);", section);
        Assert.Contains("tuning.Children.Add(serverSideCopyNote);", section);
        Assert.DoesNotContain("advanced.Children.Add(serverSideCopy);", options);
        Assert.Contains("next = next with { ServerSideCopy = serverSideCopy.IsChecked != false }", options);
        var note = Slice(options, "var serverSideCopyNote = new TextBlock", "};");
        Assert.Contains("contents are verified never uses it", note);
        Assert.DoesNotContain("Checksum", note);
        Assert.True(new TransferPolicy().ServerSideCopy);
    }
}
