using System.IO;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// Source-shape checks of the pointer gestures of the file panes (audit U3: the marquee in every view and the row a
/// drag would drop into) and of the window's chrome (audit U4: the mouse's side buttons, middle-click, drops onto
/// tabs, breadcrumbs and sidebar entries, and dragging a tab). The rules themselves are tested in
/// <see cref="MarqueeSelectionTests"/>, <see cref="DropDestinationTests"/> and <see cref="PaneMouseGestureTests"/>;
/// the UI smoke makes the gestures with the real mouse when it is started with <c>-PointerInput</c>.
/// </summary>
public class PaneGestureSourceShapeTests
{
    private static string App(string name) => File.ReadAllText(Path.Combine(UiAuditSprint3Tests.AppRoot(), name));

    [Fact]
    public void Marquee_WorksInEveryView_OnTheListThatShowsTheRows()
    {
        var marquee = App("MainWindow.Marquee.cs");
        var parts = UiAuditSprint3Tests.Slice(marquee, "private (ListViewBase List, Canvas Canvas, Rectangle Rect) MarqueeParts(", "private void OnMarqueePressed(");

        // The Details view keeps its rows in a list of its own; the other views are the pane's plain list.
        Assert.Contains("details.Visibility == Visibility.Visible", parts);
        Assert.Contains("? details.MarqueeList", parts);
        Assert.Contains("internal ListView MarqueeList => _list;", App("DetailsFileListView.cs"));

        var begin = UiAuditSprint3Tests.Slice(marquee, "private bool BeginMarquee(", "private static List<MarqueeSample> MarqueeSamples(");
        // With Ctrl it starts from the selection there is; without, from none.
        Assert.Contains("list.SelectedRanges.Select(", begin);
        Assert.Contains("list.SelectedItems.Clear();", begin);
        // A press on blank space starts it at once; a row's own press is the list's.
        var pressed = UiAuditSprint3Tests.Slice(marquee, "private void OnMarqueePressed(", "private void OnFilePointerPressed(");
        Assert.Contains("IsInsideRow(e.OriginalSource as DependencyObject, list)", pressed);
        Assert.DoesNotContain("RectIntersects", marquee);
    }

    [Fact]
    public void Marquee_BelongsToTheListAndSelectsRowsThatHaveScrolledAway()
    {
        var marquee = App("MainWindow.Marquee.cs");
        var begin = UiAuditSprint3Tests.Slice(marquee, "private bool BeginMarquee(", "private static List<MarqueeSample> MarqueeSamples(");
        var update = UiAuditSprint3Tests.Slice(marquee, "private void UpdateMarquee(", "private static void ShowMarqueeRect(");
        var apply = UiAuditSprint3Tests.Slice(marquee, "private void ApplyMarqueeSelection(", "private void OnMarqueeTick(");

        // Its start is kept in the list's own space, so scrolling does not move it.
        Assert.Contains("Anchor = new Point(start.X - originX, start.Y - originY),", begin);
        Assert.Contains("MarqueeSelection.Bounds(drag.Anchor.X, drag.Anchor.Y, position.X - originX, position.Y - originY)", update);
        // The rows it touches come from where rows lie, not from the rows on screen.
        Assert.Contains("drag.Layout.Touched(x, y, width, height)", update);
        Assert.Contains("MarqueeSelection.Resolve(drag.Initial,", update);
        Assert.DoesNotContain("RealizedContainers", update);
        // Rows that changed under it end it; it does not select by indexes that mean other rows now.
        Assert.Contains("list.Items.VectorChanged += OnMarqueeRowsChanged;", begin);
        Assert.Contains("=> FinishMarquee(applyPending: false);", marquee);
        Assert.Contains("drag.List.Items.VectorChanged -= OnMarqueeRowsChanged;", marquee);
        // Rows out of place for one move are a list still laying out; rows that stay out of place have changed.
        Assert.Contains("if (!layout.Fits(samples))", update);
        Assert.Contains("if (++drag.Misfits >= MarqueeMisfitLimit)", update);
        // The pane showing another view has its rows in another list.
        Assert.Contains("if (!ReferenceEquals(MarqueeParts(drag.Pane).List, drag.List))", update);

        // The list is given runs of rows, and only those that differ: not ten thousand rows one by one.
        Assert.Contains("MarqueeSelection.Change(drag.Applied, drag.Desired)", apply);
        Assert.Contains("drag.List.DeselectRange(new ItemIndexRange(run.Start, (uint)run.Length));", apply);
        Assert.Contains("drag.List.SelectRange(new ItemIndexRange(run.Start, (uint)run.Length));", apply);
        Assert.DoesNotContain("SelectedItems.Add(", marquee);
        Assert.Contains("MarqueeSelectionIntervalMilliseconds", apply);
    }

    [Fact]
    public void Marquee_TellsOfItsSelectionOnce_AndDoesNotSendTheListBackToWhereItBegan()
    {
        var marquee = App("MainWindow.Marquee.cs");
        var apply = UiAuditSprint3Tests.Slice(marquee, "private void ApplyMarqueeSelection(", "private void OnMarqueeTick(");

        // A list with no selection scrolls to the first row it is given: that row is one on screen.
        Assert.Contains("var first = drag.Applied.Runs.Count == 0 ? MarqueeFirstRow(drag, select) : null;", apply);
        Assert.Contains("MarqueeSelection.FirstToSelect(select, samples.Select(sample => sample.Index), nearest.Index)", apply);
        Assert.True(
            apply.IndexOf("drag.List.SelectRange(new ItemIndexRange(index, 1));", StringComparison.Ordinal)
            < apply.IndexOf("foreach (var run in select.Runs)", StringComparison.Ordinal),
            "the row on screen is selected before the runs");

        // The list raises a change for every run; the window hears of the selection once, after the last.
        Assert.Contains("details.ChangeSelection(deselect.Runs, select.Runs, first);", apply);
        Assert.Contains("_marqueeChangingSelection = true;", apply);
        Assert.Contains("_marqueeChangingSelection = false;", apply);
        Assert.Contains("SelectionChangedTo(drag.Pane, newest, ReferenceEquals(drag.List, ActiveFileList));", apply);
        var events = App("MainWindow.FileListEvents.cs");
        Assert.Contains("if (_applyingWorkspace || _marqueeChangingSelection || _workspace is null)", events);

        var details = App("DetailsFileListView.cs");
        var change = UiAuditSprint3Tests.Slice(details, "internal void ChangeSelection(", "private bool _changingSelectionByRuns;");
        Assert.Contains("_changingSelectionByRuns = true;", change);
        Assert.Contains("foreach (var range in _list.SelectedRanges)", change);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(change, @"SelectionChanged\?\.Invoke\("));
        var changed = UiAuditSprint3Tests.Slice(details, "private void OnListSelectionChanged(", "private void SyncSelectedRowsFromList()");
        Assert.True(
            changed.IndexOf("if (_changingSelectionByRuns)", StringComparison.Ordinal) < changed.IndexOf("SyncSelectedRowsFromList();", StringComparison.Ordinal),
            "the whole selection is not read back for every run");
    }

    [Fact]
    public void Marquee_ScrollsTheListAtTheEdgesAndWithTheWheel()
    {
        var marquee = App("MainWindow.Marquee.cs");
        var tick = UiAuditSprint3Tests.Slice(marquee, "private void OnMarqueeTick(", "private static void ScrollMarqueeList(");
        var scroll = UiAuditSprint3Tests.Slice(marquee, "private static void ScrollMarqueeList(", "private void OnMarqueeListScrolled(");
        var wheel = UiAuditSprint3Tests.Slice(marquee, "private void OnFilePointerWheelChanged(", "private void UpdateMarquee(");
        var scrolled = UiAuditSprint3Tests.Slice(marquee, "private void OnMarqueeListScrolled(", "private void FinishMarquee(");

        Assert.Contains("MarqueeScroll.Step(drag.Position.Y, drag.Canvas.ActualHeight, seconds)", tick);
        // A press held still near an edge is not a drag: nothing scrolls until the pointer has moved.
        Assert.Contains("if (drag.Moved)", tick);
        Assert.Contains("scroller.ChangeView(null, target, null, disableAnimation: true);", scroll);
        Assert.Contains("Math.Clamp(from + step, 0, scroller.ScrollableHeight)", scroll);
        // The file area holds the pointer while the marquee is dragged, so the wheel has to be passed on.
        Assert.Contains("MarqueeScroll.WheelStep(turned,", wheel);
        Assert.Contains("e.Handled = true;", wheel);
        // However the list scrolled, the marquee follows it.
        Assert.Contains("UpdateMarquee(drag.Position);", scrolled);
        Assert.Contains("scroller.ViewChanged += OnMarqueeListScrolled;", marquee);
        Assert.Contains("scroller.ViewChanged -= OnMarqueeListScrolled;", marquee);
    }

    [Fact]
    public void Marquee_StartsFromTheEmptyPartOfARow_AndTheIconAndNameStillDragTheRow()
    {
        var marquee = App("MainWindow.Marquee.cs");
        var pressed = UiAuditSprint3Tests.Slice(marquee, "private void OnFilePointerPressed(object sender, PointerRoutedEventArgs e, PaneId pane)", "private void OnFilePointerMoved(");
        var moved = UiAuditSprint3Tests.Slice(marquee, "private void OnFilePointerMoved(", "private void OnFilePointerEnded(");

        // The press is only remembered: a click still selects the row. A drag from there becomes the marquee.
        Assert.Contains("MarqueeStart.FromRow(", pressed);
        Assert.Contains("onIconOrName: rowView?.IsOnIconOrName(e) ?? false,", pressed);
        Assert.Contains("PointerDeviceType.Mouse or Microsoft.UI.Input.PointerDeviceType.Pen", pressed);
        Assert.Contains("IsInsideAControl(source)", pressed);
        Assert.DoesNotContain("e.Handled = true", pressed);
        Assert.DoesNotContain("CapturePointer", pressed);
        Assert.Contains("MarqueeStart.HasMoved(press.Start.X, press.Start.Y, point.Position.X, point.Position.Y) && StartMarqueeFromPress()", moved);

        // A row holds the pointer until the list takes the press for a drag, and it cannot be taken from the row.
        // So the press stays remembered when the file area is refused the pointer, and the marquee starts when the
        // list asks whether to drag the row.
        var fromPress = UiAuditSprint3Tests.Slice(marquee, "private bool StartMarqueeFromPress()", "private bool MarqueeTakesListDrag()");
        Assert.Contains("if (_marqueePress is not { } press || !BeginMarquee(press.Pane, press.Container, press.Pointer, press.Start, press.Modifiers))", fromPress);
        Assert.True(
            fromPress.IndexOf("!BeginMarquee(", StringComparison.Ordinal) < fromPress.IndexOf("_marqueePress = null;", StringComparison.Ordinal),
            "the press is forgotten only once the marquee has begun");
        var begin = UiAuditSprint3Tests.Slice(marquee, "private bool BeginMarquee(", "private static List<MarqueeSample> MarqueeSamples(");
        Assert.True(
            begin.IndexOf("if (!container.CapturePointer(pointer))", StringComparison.Ordinal) < begin.IndexOf("list.SelectedItems.Clear();", StringComparison.Ordinal),
            "a marquee that could not take the pointer changes nothing");

        // The list handles a press on its rows, so the file area listens to handled events too.
        var pane = App("PaneView.xaml.cs");
        foreach (var routed in new[]
                 {
                     "PointerPressedEvent", "PointerMovedEvent", "PointerReleasedEvent", "PointerCanceledEvent",
                     "PointerCaptureLostEvent", "PointerWheelChangedEvent",
                 })
        {
            Assert.Matches($@"PartFileViewport\.AddHandler\({routed}, new PointerEventHandler\([^;]+\), handledEventsToo: true\);", pane);
        }

        // The list's own drag of the row is called off for such a press, in both kinds of list.
        var transfer = App("MainWindow.Transfer.cs");
        Assert.Contains("if (MarqueeTakesListDrag() || !PopulateFileDragData(e.Items.OfType<FileRow>(), e.Data))", transfer);
        Assert.Contains("e.Cancel = MarqueeTakesListDrag() || !PopulateFileDragData(e.Rows, e.Data);", transfer);
        Assert.Contains("private bool MarqueeTakesListDrag() => _marquee is not null || StartMarqueeFromPress();", marquee);

        // The name is as wide as its text, not as its column.
        var row = App("FileRowView.xaml.cs");
        var onName = UiAuditSprint3Tests.Slice(row, "public bool IsOnIconOrName(PointerRoutedEventArgs e)", "MarqueeStart.OnHandle(point.X, point.Y, icon, name, RowRoot.ActualHeight);");
        Assert.Contains("MarqueeStart.TextSpan(text.ActualWidth, text.DesiredSize.Width, side)", onName);
        Assert.Contains("image.TransformToVisual(RowRoot)", onName);
        Assert.Contains("if (IsRenaming)", onName);
    }

    [Fact]
    public void Marquee_EndsWhenTheFileAreaLosesThePointer_NotWhenARowDoes()
    {
        var marquee = App("MainWindow.Marquee.cs");
        var lost = UiAuditSprint3Tests.Slice(marquee, "private void OnFilePointerCaptureLost(", "private void OnFilePointerWheelChanged(");
        var finish = UiAuditSprint3Tests.Slice(marquee, "private void FinishMarquee(", "private static bool IsInsideRow(");

        // A row that hands the pointer over to the marquee reports the same event from further down.
        Assert.Contains("ReferenceEquals(e.OriginalSource, drag.Container)", lost);
        // The marquee is over before the pointer is let go, so letting it go does not end it twice.
        Assert.True(finish.IndexOf("_marquee = null;", System.StringComparison.Ordinal) < finish.IndexOf("ReleasePointerCapture", System.StringComparison.Ordinal));
        Assert.Contains("ApplyMarqueeSelection(drag, force: true);", finish);
        Assert.Contains("_marqueeTimer?.Stop();", finish);
    }

    [Fact]
    public void DetailsList_KeepsTheRowTestAndTheRowByRowSelectionOtherCallersUse()
    {
        var details = App("DetailsFileListView.cs");
        var select = UiAuditSprint3Tests.Slice(details, "public void SelectRows(", "public FileRowView? RealizedRowView(");

        // Through the list's own selection, so SelectionChanged reaches the window as it does for a click; the
        // bulk SetSelection suppresses it.
        Assert.Contains("_list.SelectedItems.Remove(selected);", select);
        Assert.Contains("_list.SelectedItems.Add(row);", select);
        Assert.DoesNotContain("_suppressSelectionChanged", select);
        Assert.DoesNotContain("SetSelection(", select);
        Assert.Contains("public bool IsInsideRow(DependencyObject? source)", details);
    }

    [Fact]
    public void ADrag_ShowsTheFolderRowItWouldDropInto()
    {
        var transfer = App("MainWindow.Transfer.cs");
        var over = UiAuditSprint3Tests.Slice(transfer, "private void HandleFileDragOver(", "private async Task HandleFileDropAsync(");

        // Cancelling a drag over the other pane must not leave keyboard actions aimed at it.
        Assert.DoesNotContain("ActivatePane", over);
        // The row when the drop goes into the folder under the pointer, the pane when it goes into the pane's own.
        Assert.Contains("SetPaneDragHighlight(pane, valid && !target.OntoFolder);", over);
        Assert.Contains("ShowDropTargetRow(pane, valid && target.OntoFolder ? hovered : null);", over);

        // Every way a drag ends takes the mark away: leaving, dropping, and the end of a drag from either list.
        var clear = UiAuditSprint3Tests.Slice(transfer, "private void ClearPaneDragHighlights()", "private void OnPrimaryFileDragOver(");
        Assert.Contains("ShowDropTargetRow(PaneId.Primary, null);", clear);
        foreach (var handler in new[]
                 {
                     "private void OnFileDragLeave(", "private async Task HandleFileDropAsync(",
                     "private void OnFileDragItemsCompleted(", "private void OnDetailsRowsDragCompleted(",
                 })
        {
            var start = transfer.IndexOf(handler, System.StringComparison.Ordinal);
            Assert.True(start >= 0, $"{handler} was not found.");
            Assert.Contains("ClearPaneDragHighlights();", transfer[start..(start + 400)]);
        }

        var show = UiAuditSprint3Tests.Slice(transfer, "private void ShowDropTargetRow(", "private FileRowView? RealizedRowView(");
        Assert.Contains("_dropTargetRowView?.SetDropTarget(false);", show);
        Assert.Contains("view?.SetDropTarget(true);", show);
    }

    [Fact]
    public void TheWindow_TakesTheMousesSideAndMiddleButtonsWhereverTheyArePressed()
    {
        var gestures = App("MainWindow.PaneGestures.cs");

        // Buttons and list rows handle the presses they get, so the window asks for handled events too.
        Assert.Contains("RootGrid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnWindowPointerPressed), true);", gestures);
        Assert.Contains("AttachPaneGestureHandlers();", App("MainWindow.xaml.cs"));
        var pressed = UiAuditSprint3Tests.Slice(gestures, "private async void OnWindowPointerPressed(", "private PaneId? PaneContaining(");
        Assert.Contains("PaneMouseGestures.HistoryStep(buttons.IsXButton1Pressed, buttons.IsXButton2Pressed)", pressed);
        Assert.Contains("var pane = PaneContaining(source) ?? ActiveUiPane;", pressed);
        Assert.Contains("GoHistory(pane, step)", pressed);
        Assert.Contains("buttons.IsMiddleButtonPressed && MiddleClickFolder(source) is { } folder", pressed);
        Assert.Contains("OpenFolderInNewTabAsync(folder.Pane, folder.Path)", pressed);

        var folder = UiAuditSprint3Tests.Slice(gestures, "private PanePath? MiddleClickFolder(", "private static string? SidebarPathOf(");
        // A tab is closed by a middle-click, as before: the walk up stops there and opens nothing.
        Assert.True(folder.IndexOf("case FrameworkElement { Tag: PaneTab }:", System.StringComparison.Ordinal)
            < folder.IndexOf("case Button { Tag: PanePath crumb }:", System.StringComparison.Ordinal));
        Assert.Contains("return row.IsDir ? new PanePath(row.Pane, row.Path) : null;", folder);
        Assert.Contains("new PanePath(_workspace.SidebarTarget, path)", folder);
        Assert.Contains("select.PointerPressed += OnTabPointerPressed;", App("MainWindow.Chrome.cs"));
    }

    [Fact]
    public void Tabs_AndSidebarEntries_TakeDroppedFilesByTheRulesOfAPane()
    {
        var gestures = App("MainWindow.PaneGestures.cs");
        var chrome = App("MainWindow.Chrome.cs");

        // The WinUI smoke checks live breadcrumb targets and exercises a drop with -PointerInput.
        Assert.Contains("AttachTabGestures(select, chrome);", UiAuditSprint3Tests.Slice(chrome, "private void RebuildTabs(", "private MenuFlyout CreateTabContextFlyout("));
        Assert.Contains("AttachPathDropTarget(chrome);", gestures);
        Assert.Contains("private ListView[] SidebarPathLists() => [QuickAccessList, DriveList, FolderTreeList, BookmarksList, RecentsList];", gestures);
        Assert.Contains("list.DragOver += OnSidebarDragOver;", gestures);
        Assert.Contains("list.Drop += OnSidebarDrop;", gestures);

        var over = UiAuditSprint3Tests.Slice(gestures, "private void HandlePathDragOver(", "private async Task HandlePathDropAsync(");
        Assert.Contains("DropDestination.CanReceive(destination)", over);
        Assert.Contains("DropDestination.IsValidDrop(_dragPaths, destination!, move)", over);
        // A drag from another program is taken only when it carries files.
        Assert.Contains("e.DataView.Contains(StandardDataFormats.StorageItems)", over);
        Assert.Contains("ShowDropTargetChrome(valid ? target : null);", over);

        var drop = UiAuditSprint3Tests.Slice(gestures, "private async Task HandlePathDropAsync(", "private void ShowDropTargetChrome(");
        Assert.Contains("ClearPaneDragHighlights();", drop);
        Assert.Contains("var deferral = e.GetDeferral();", drop);
        Assert.Contains("deferral.Complete();", drop);
        Assert.Contains("SetStatusText(\"Cannot drop into that location\");", drop);
        Assert.Contains("TransferWithConflictAsync(sources.ToArray(), destination!, move)", drop);

        // One rule for move or copy, in the panes as well.
        var transfer = App("MainWindow.Transfer.cs");
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(transfer, @"DropDestination\.IsMove\(").Count);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(gestures, @"DropDestination\.IsMove\(").Count);
        Assert.Contains("ShowDropTargetChrome(null);", UiAuditSprint3Tests.Slice(transfer, "private void ClearPaneDragHighlights()", "private void OnPrimaryFileDragOver("));
    }

    [Fact]
    public void ATab_IsReorderedByADragOrFromTheKeyboard()
    {
        var gestures = App("MainWindow.PaneGestures.cs");

        // A button keeps the pointer from press to release, so the drag is followed on the button, with handled
        // events too; the strip is rebuilt only by the move itself, when the tab is let go.
        foreach (var handler in new[] { "PointerPressedEvent, new PointerEventHandler(OnTabDragPressed)", "PointerMovedEvent, new PointerEventHandler(OnTabDragMoved)", "PointerReleasedEvent, new PointerEventHandler(OnTabDragReleased)" })
        {
            Assert.Contains("select.AddHandler(UIElement." + handler + ", true);", gestures);
        }

        // The button gives the pointer up before a handler added to it hears of the release, so the drag also ends
        // where the pointer is lost; lost with the mouse button still down, nothing moves.
        Assert.Contains("select.PointerCaptureLost += OnTabDragReleased;", gestures);
        var moved = UiAuditSprint3Tests.Slice(gestures, "private void OnTabDragMoved(", "private void OnTabDragReleased(");
        Assert.Contains("Math.Abs(point.Position.X - drag.StartX) < TabDragThreshold", moved);
        Assert.DoesNotContain("MoveTab(", moved);
        var released = UiAuditSprint3Tests.Slice(gestures, "private void OnTabDragReleased(", "private void EndTabDrag()");
        Assert.Contains("if (!drag.Moving || _workspace is null)", released);
        Assert.Contains("_workspace.MoveTab(drag.Tab.TabId, drag.Tab.Pane, index);", released);
        Assert.True(released.IndexOf("if (point.Properties.IsLeftButtonPressed)", System.StringComparison.Ordinal) is > 0 and var pressed
            && pressed < released.IndexOf("_workspace.MoveTab(", System.StringComparison.Ordinal));
        Assert.Contains("StripReorder.TargetIndex(", released);

        var keys = UiAuditSprint3Tests.Slice(App("MainWindow.FileListEvents.cs"), "private async void OnTabKeyDown(", "private async void OnQuickAccessClick(");
        // Not Ctrl+Shift+Left and Right, which switch panes: the browsers' Ctrl+Shift+PageUp and PageDown.
        Assert.Contains("if (e.Key is VirtualKey.PageUp or VirtualKey.PageDown)", keys);
        Assert.Contains("if (IsKeyDown(VirtualKey.Control) && IsKeyDown(VirtualKey.Shift))", keys);
        Assert.Contains("TryMoveTabWithKeyboard(tab, e.Key == VirtualKey.PageDown ? 1 : -1);", keys);
        Assert.Contains("new(\"pane.focusPrimary\", [\"Alt+1\", \"Ctrl+Shift+Left\"]", File.ReadAllText(Path.Combine(UiAuditSprint3Tests.FindRepoRoot(), "SimpleFile.Core", "KeyboardShortcutMap.cs")));
        Assert.Contains("StripReorder.Step(index, tabs.Count, delta)", gestures);
    }

    [Fact]
    public void TheOmnibar_AndThePathBoxes_ShareOneSuggestionListThatTheKeyboardWorks()
    {
        var path = App("MainWindow.Path.cs");
        var omnibar = App("MainWindow.Omnibar.cs");

        // The omnibar asks while it has the focus and the user is typing, not when its text is synced.
        var changed = UiAuditSprint3Tests.Slice(omnibar, "private void OnOmnibarTextChanged(", "private void FocusOmnibar(");
        Assert.Contains("if (_syncingOmnibar || _applyingWorkspace || !_omnibarFocused)", changed);
        Assert.Contains("_ = UpdateOmnibarSuggestionsAsync();", changed);
        var update = UiAuditSprint3Tests.Slice(path, "private async Task UpdateOmnibarSuggestionsAsync()", "private async Task<IEnumerable<string>?> ListFolderCandidatesAsync(");
        Assert.Contains("OmnibarSuggestions.Request(OmnibarInput.Text, _omnibarMode, _workspace.Pane(pane).Path)", update);
        Assert.Contains("await Task.Delay(PathSuggestDebounceMilliseconds);", update);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(update, @"token != Volatile\.Read\(ref _pathSuggestToken\)").Count);
        Assert.Contains("OmnibarSuggestions.CommandSuggestions(request.Query)", update);
        Assert.Contains("OmnibarSuggestions.FolderSuggestions(candidates, request.Prefix)", update);
        Assert.Contains("HideSuggestions(OmnibarInput);", UiAuditSprint3Tests.Slice(omnibar, "private void OnOmnibarLostFocus(", "private bool IsOmnibarModeButtonFocused()"));

        // One list, and its keys are taken before the box sees them.
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(path, @"new Flyout\b"));
        Assert.Contains("box.PreviewKeyDown += OnSuggestBoxPreviewKeyDown;", App("MainWindow.xaml.cs"));
        Assert.Contains("foreach (var box in new[] { OmnibarInput, PrimaryPathInput, SecondaryPathInput })", App("MainWindow.xaml.cs"));
        var keys = UiAuditSprint3Tests.Slice(path, "private void OnSuggestBoxPreviewKeyDown(", "private async Task HandlePathKey(");
        Assert.Contains("if (!_suggestionsOpen || !ReferenceEquals(sender, _suggestBox)", keys);
        Assert.Contains("OmnibarSuggestions.MoveSelection(list.SelectedIndex, _suggestions.Count, e.Key == VirtualKey.Down ? 1 : -1)", keys);
        Assert.Contains("case VirtualKey.Tab when !IsKeyDown(VirtualKey.Shift):", keys);
        // Enter takes a line only when one is chosen; otherwise it still runs what is typed.
        Assert.Contains("case VirtualKey.Enter when list.SelectedIndex >= 0:", keys);
        Assert.Contains("case VirtualKey.Escape:", keys);

        // Hidden is closed at once, not when the flyout says so later: Enter after Tab must run the typed path, not
        // take the line of a list that is gone.
        var hide = UiAuditSprint3Tests.Slice(path, "private void HidePathSuggestions()", "private void HideSuggestions(TextBox box)");
        Assert.True(hide.IndexOf("_suggestionsOpen = false;", System.StringComparison.Ordinal) is > 0 and var closed
            && closed < hide.IndexOf("_pathSuggestFlyout?.Hide();", System.StringComparison.Ordinal));
        Assert.Contains("_suggestions = [];", hide);
        Assert.Contains("_suggestionsOpen = true;", UiAuditSprint3Tests.Slice(path, "private void ShowSuggestions(", "private void HidePathSuggestions()"));

        var accept = UiAuditSprint3Tests.Slice(path, "private void AcceptSuggestion(int index)", "private void OnSuggestBoxPreviewKeyDown(");
        Assert.Contains("await RunAppCommandAsync(suggestion.Value);", accept);
        Assert.Contains("OmnibarSuggestions.AcceptedFolderText(suggestion.Value)", accept);
        Assert.Contains("box.Focus(FocusState.Programmatic);", accept);
    }

    [Fact]
    public void ADetailsColumn_IsMovedByDraggingItsHeaderOrFromItsMenu()
    {
        var columns = App("MainWindow.Columns.cs");

        Assert.Contains("AttachColumnHeaderDrag(button, column.Id, pane);", UiAuditSprint3Tests.Slice(columns, "private void ApplyColumnHeader(", "private MenuFlyout CreateColumnsFlyout("));
        var attach = UiAuditSprint3Tests.Slice(columns, "private void AttachColumnHeaderDrag(", "private void OnColumnHeaderDragMoved(");
        // The name column stays first, so its header is not dragged.
        Assert.Contains("if (columnId == \"name\")", attach);
        Assert.Contains("button.PointerCaptureLost += OnColumnHeaderDragReleased;", attach);
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(attach, @"button\.AddHandler\(UIElement\.Pointer\w+Event, new PointerEventHandler\(").Count);

        var released = UiAuditSprint3Tests.Slice(columns, "private void OnColumnHeaderDragReleased(", "private void EndColumnHeaderDrag()");
        Assert.Contains("point.Properties.IsLeftButtonPressed", released);
        // By the column under the pointer, not by its place on screen: a narrow pane shows another order.
        Assert.Contains("workspace.ColumnsFor(drag.Pane).VisibleIds.IndexOf(targetId)", released);
        Assert.Contains("ApplyColumnMove(drag.Pane, drag.ColumnId, index);", released);

        var apply = UiAuditSprint3Tests.Slice(columns, "private void ApplyColumnMove(", "private void AppendColumnsMenu(");
        Assert.Contains("workspace.MoveColumn(pane, columnId, index)", apply);
        Assert.Contains("workspace.SaveUiSettingsAsync()", apply);

        var menu = UiAuditSprint3Tests.Slice(columns, "private MenuFlyout CreateColumnsFlyout(", "private ColumnHeaderDrag? _columnHeaderDrag;");
        Assert.Contains("Text = \"Move column\", Items = { moveLeft, moveRight }", menu);
        Assert.Contains("SetName(moveLeft, \"Move Column Left\")", menu);
        Assert.Contains("SetName(moveRight, \"Move Column Right\")", menu);
        Assert.Contains("moveLeft.IsEnabled = layout?.CanMove(columnId, -1) == true;", menu);
        Assert.Contains("moveRight.IsEnabled = layout?.CanMove(columnId, 1) == true;", menu);
    }

    [Fact]
    public void TheDividers_AreResizedFromTheKeyboardThroughTheSameSettingsAsADrag()
    {
        var routing = App("MainWindow.CommandRouting.cs");
        var resize = App("MainWindow.ResizeCommands.cs");

        foreach (var route in new[]
                 {
                     "[\"sidebar-wider\"] = () => ResizeSidebarAsync(1),", "[\"sidebar-narrower\"] = () => ResizeSidebarAsync(-1),",
                     "[\"preview-wider\"] = () => ResizePreviewAsync(1),", "[\"preview-narrower\"] = () => ResizePreviewAsync(-1),",
                     "[\"pane-divider-left\"] = () => MovePaneDividerAsync(-1),", "[\"pane-divider-right\"] = () => MovePaneDividerAsync(1),",
                     "[\"panel-larger\"] = () => ResizeDockedPanelAsync(1),", "[\"panel-smaller\"] = () => ResizeDockedPanelAsync(-1),",
                 })
        {
            Assert.Contains(route, routing);
        }

        Assert.Contains("UiSettings.StepSidebarWidth(workspace.Settings.SidebarWidth, direction)", resize);
        Assert.Contains("ApplySidebarLayout();", resize);
        Assert.Contains("UiSettings.StepPreviewWidth(workspace.Settings.PreviewWidth, direction)", resize);
        Assert.Contains("ApplyPreviewVisibility();", resize);
        Assert.Contains("UiSettings.StepDualPanePrimaryWidth(current, direction, available)", resize);
        Assert.Contains("ApplyDualPaneLayout();", resize);
        Assert.Contains("ResizePluginPanelBy(Math.Sign(direction) * UiSettings.ResizeCommandStep);", resize);
        // Each saves, as letting go of a grip does, and says so when there is nothing to resize.
        Assert.Equal(4, System.Text.RegularExpressions.Regex.Matches(resize, @"return workspace\.SaveUiSettingsAsync\(\);").Count);
        Assert.Contains("SetStatusText(\"The sidebar is hidden\");", resize);
    }

    [Fact]
    public void BrushesSetFromCode_FollowWindowsIntoHighContrast()
    {
        var lookup = App("ThemeResourceLookup.cs");

        Assert.Contains("highContrast ? \"HighContrast\" : light ? \"Light\" : \"Dark\";", lookup);
        Assert.Contains("var themeKey = ThemeKey(IsHighContrast(), owner.ActualTheme switch", lookup);
        Assert.Contains("SPI_GETHIGHCONTRAST = 0x0042", lookup);
        // The dictionary it then reads has every brush the other two have.
        var app = App("App.xaml");
        var dark = UiAuditSprint3Tests.Slice(app, "<ResourceDictionary x:Key=\"Dark\">", "</ResourceDictionary>");
        var highContrast = UiAuditSprint3Tests.Slice(app, "<ResourceDictionary x:Key=\"HighContrast\">", "</ResourceDictionary>");
        var keys = System.Text.RegularExpressions.Regex.Matches(dark, "x:Key=\"(Sf\\w+Brush)\"").Select(match => match.Groups[1].Value).ToArray();
        Assert.NotEmpty(keys);
        foreach (var key in keys)
        {
            Assert.Contains($"x:Key=\"{key}\"", highContrast);
        }
    }

    [Fact]
    public void ARowView_DrawsTheDropMarkAndDropsItWhenItIsRecycled()
    {
        var xaml = App("FileRowView.xaml");
        var outline = UiAuditSprint3Tests.Slice(xaml, "x:Name=\"DropTargetOutline\"", "/>");
        Assert.Contains("BorderBrush=\"{ThemeResource SfAccentBrush}\"", outline);
        Assert.Contains("IsHitTestVisible=\"False\"", outline);
        Assert.Contains("Visibility=\"Collapsed\"", outline);
        // Behind the row's cells.
        Assert.True(xaml.IndexOf("x:Name=\"DropTargetOutline\"", System.StringComparison.Ordinal)
            < xaml.IndexOf("x:Name=\"RowGrid\"", System.StringComparison.Ordinal));

        var view = App("FileRowView.xaml.cs");
        var rowChanged = UiAuditSprint3Tests.Slice(view, "private static void OnRowChanged(", "private void OnLoaded(");
        Assert.Contains("view.SetDropTarget(false);", rowChanged);
    }
}
