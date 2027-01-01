#if DEBUG
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using SimpleFile.Ipc;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class FolderBranchPicker
{
    // Replay a selection already dispatched by the picker, even after the popup was retired.
    internal Action<string, BranchTarget> QueuedSelection => _choose;
    internal bool ReadingEnabled => _active;
}

internal sealed partial class UiSmokeDriver
{
    private void SmokeRowSnapshots(string folder, List<object> results)
    {
        var oldSize = EntryPresentation.SizeFormat;
        var oldDate = EntryPresentation.DateFormat;
        try
        {
            EntryPresentation.Configure("bytes", "iso");
            var item = new FileEntry
            {
                Name = "harbor.jpg", Path = Path.Combine(folder, "harbor.jpg"), Extension = "jpg",
                Modified = "2026-10-11 13:51", Created = "2026-10-09 09:31", Accessed = "2026-10-12 18:43",
                Size = 16384,
            };
            var directory = new FileEntry { Name = Path.GetFileName(folder), Path = folder, IsDir = true };
            var columns = new ColumnLayout().Columns;
            string[] Cells(FileEntry entry) => columns.Select(c => EntryPresentation.CellText(entry, c)).ToArray();
            bool Matches(FileRow row, string[] expected) => columns.Select(c => row.ColumnText(c.Id)).SequenceEqual(expected);
            var before = FileRow.From(item);
            var original = Cells(item);
            var pending = FileRow.From(directory);
            var folderCells = Cells(directory);
            SmokeAssert(before.CanReuseInFolder(PaneId.Primary) && before.StillRepresents(item)
                && !before.CanReuseInFolder(PaneId.Secondary), "A plain row can only be reused in its own pane");

            // All four values change before the presenter reads any of the old cells.
            EntryPresentation.Configure("binary", "system");
            SmokeAssert(!before.CanReuseInFolder(PaneId.Primary), "A row retained its old date and size formats");
            item.Facts = new Dictionary<string, EntryFact>
            {
                [LazyColumns.Dimensions] = new() { State = EntryFact.Ready, Text = "2400 × 1600" },
                [LazyColumns.Camera] = new() { State = EntryFact.None },
            };
            directory.Facts = new Dictionary<string, EntryFact>
            {
                [LazyColumns.FolderSize] = new() { State = EntryFact.Ready, Sort = 0 },
                [LazyColumns.ItemCount] = new() { State = EntryFact.Ready, Sort = 0 },
            };
            directory.ItemCount = 0;
            var after = FileRow.From(item);
            var empty = FileRow.From(directory);
            SmokeAssert(Matches(before, original) && Matches(pending, folderCells)
                && Matches(after, Cells(item)) && Matches(empty, Cells(directory)), "Deferred cells mixed two versions of an entry.");
            SmokeAssert(!_panes.SameFileRow(before, after) && !_panes.SameFileRow(pending, empty)
                && !before.SameLazyCells(after) && !pending.SameLazyCells(empty)
                && !before.StillRepresents(item) && !pending.StillRepresents(directory)
                && _panes.SameFileRow(after, FileRow.From(item)), "The virtual view missed a metadata update.");
            void CheckChangedRow(Action<FileRow> change)
            {
                var changed = FileRow.From(item);
                change(changed);
                SmokeAssert(!changed.CanReuseInFolder(PaneId.Primary), "A folder refresh kept stale row state");
            }
            CheckChangedRow(row => row.IsResult = true);
            CheckChangedRow(row => row.Difference = PaneDifference.OnlyHere);
            CheckChangedRow(row => row.DecorationText = "Modified");
            CheckChangedRow(row => row.DecorationPlugins = new HashSet<string> { "test" });
            item.Labels = [new Tag { Name = "Projects" }];
            SmokeAssert(!FileRow.From(item).CanReuseInFolder(PaneId.Primary), "A label could survive removal");
            item.Annotation = new FileAnnotation { Rating = 3 };
            SmokeAssert(!after.StillRepresents(item), "A new rating could be hidden");
            results.Add(new { scenario = "row-snapshots", cells = 4 * columns.Count, folderRefresh = true });
        }
        finally { EntryPresentation.Configure(oldSize, oldDate); }
    }

    private static void SmokeRecycledBadges(string path, List<object> results)
    {
        var pane = PaneId.Primary;
        var original = FileListViewHost.ViewFor(pane);
        var size = FileListViewHost.IconSizeFor(pane);
        try
        {
            foreach (var (view, iconSize) in new[] { ("list", 20), ("details", 20), ("content", 32), ("tiles", 32), ("tiles", 96) })
            {
                FileListViewHost.Apply(pane, view, iconSize);
                var plain = new FileRow { Pane = pane, Name = "Budget.csv", Path = path };
                var linked = new FileRow { Pane = pane, Name = "Shortcut", Path = path,
                    IsSymlink = true, LinkState = "broken", LinkBadge = "\uE71B", TagColor = "#32A852" };
                var control = new FileRowView { Row = plain };
                var tree = control.Content;
                IEnumerable<FontIcon> Badges() => SmokeDescendants<FontIcon>(tree).Where(b => b.Glyph == linked.LinkBadge);
                var tags = () => SmokeDescendants<Microsoft.UI.Xaml.Shapes.Ellipse>(tree);
                SmokeAssert(!tags().Any() && !Badges().Any(), $"Unexpected initial adornments in {view}.");
                control.Row = linked;
                var badge = Badges().Single();
                var marker = tags().Single();
                var icon = SmokeDescendants<Image>(tree).Single();
                SmokeAssert(ReferenceEquals(badge.Parent, icon.Parent) && Grid.GetColumn(badge) == Grid.GetColumn(icon)
                    && Grid.GetRow(badge) == Grid.GetRow(icon) && ReferenceEquals(marker.Parent, icon.Parent)
                    && Grid.GetColumn(marker) == 0, $"Incorrect marker placement in {view} at {iconSize}px.");
                SmokeAssert(badge.Visibility == Microsoft.UI.Xaml.Visibility.Visible &&
                    marker.Visibility == Microsoft.UI.Xaml.Visibility.Visible, $"Missing link or tag in {view}.");
                control.Row = plain;
                SmokeAssert(badge.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed &&
                    marker.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed, $"Recycled {view} row retained a badge.");
                control.Row = linked;
                SmokeAssert(Badges().Single() == badge && tags().Single() == marker &&
                    marker.Visibility == Microsoft.UI.Xaml.Visibility.Visible && badge.Visibility == Microsoft.UI.Xaml.Visibility.Visible,
                    $"The {view} row created duplicate adornments.");
            }
            results.Add(new { scenario = "recycled-badges", presentations = 5 });
        }
        finally { FileListViewHost.Apply(pane, original, size); }
    }

    private async Task SmokeLinkedPanesAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var current = workspace.CaptureLayout();
        var folders = Path.Combine(root, "links-" + Guid.NewGuid().ToString("N"), "Studio", "Photo library", "Projects");
        var left = Path.Combine(folders, "Working set");
        var right = Path.Combine(folders, "Archive");
        var l = Directory.CreateDirectory(Path.Combine(left, "2026")).FullName;
        var r = Directory.CreateDirectory(Path.Combine(right, "2026")).FullName;
        await File.WriteAllTextAsync(Path.Combine(l, "Budget.csv"), "left");
        await File.WriteAllTextAsync(Path.Combine(r, "Budget.csv"), "Other version");
        SmokeRowSnapshots(l, results);
        SmokeRecycledBadges(Path.Combine(l, "Budget.csv"), results);
        await File.WriteAllTextAsync(Path.Combine(l, "Notes.txt"), "only here");
        Directory.CreateDirectory(Path.Combine(l, "Field images"));
        foreach (var folder in new[] { "Lake Superior", "Mountain trails", "Product photos", "Reference photos" })
        {
            Directory.CreateDirectory(Path.Combine(l, folder));
            Directory.CreateDirectory(Path.Combine(r, folder));
        }
        foreach (var file in new[] { "Contact sheet.pdf", "Delivery checklist.txt", "Location notes.txt", "Photo credits.csv" })
        {
            var sample = new byte[2530 + file.Length * 914];
            if (file.EndsWith(".pdf")) sample = new byte[1319296];
            await File.WriteAllBytesAsync(Path.Combine(l, file), sample);
            File.Copy(Path.Combine(l, file), Path.Combine(r, file));
        }
        await File.WriteAllTextAsync(Path.Combine(r, "December edits.txt"), "For review");
        await workspace.NavigatePaneAsync(PaneId.Primary, left);
        if (!workspace.DualPaneEnabled) await workspace.ToggleDualPaneAsync();
        await workspace.NavigatePaneAsync(PaneId.Secondary, right);
        await _layout.TogglePaneLinkAsync();
        await workspace.NavigatePaneAsync(PaneId.Primary, l);
        await workspace.PendingLink;
        await SmokeWaitAsync(() => workspace.PairedLocations && _panes.PrimaryFiles.Any(row => row.Difference == PaneDifference.Size)
            && _panes.PrimaryFiles.Count(row => row.Difference == PaneDifference.OnlyHere) == 2, "linked pane comparison");
        SmokeAssert(workspace.ActivePane == PaneId.Primary && workspace.Secondary.Path == r, "The counterpart took focus.");
        await Task.Delay(220);
        await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "paired-folders.png"));
        var caption = _commands.PrimaryToolbarPanel.AddressCaption;
        SmokeAssert(caption.StartsWith(Path.GetPathRoot(l)!) && caption.EndsWith("2026") && _navigation.OmnibarInput.Text == l,
            $"The displayed path lost its root, folder or actual address. {caption}");
        _navigation.SetOmnibarMode(OmnibarMode.Navigate, focus: true);
        await SmokeWaitAsync(() => _commands.PrimaryToolbarPanel.AddressCaption == l && _navigation.OmnibarInput.SelectedText == l,
            "the editable full path");
        results.Add(new { scenario = "address-caption", shortened = l != caption, intact = _navigation.OmnibarInput.Text == l });
        var linked = workspace.CaptureLayout();
        await workspace.NavigatePaneAsync(PaneId.Primary, Path.Combine(l, "Field images"));
        await workspace.PendingLink;
        await SmokeWaitAsync(() => _navigation.OmnibarInput.Text == Path.Combine(l, "Field images"), "focused address following navigation");
        _navigation.OmnibarInput.Text = "Unfinished draft";
        SmokeAssert(!workspace.PairedLocations && workspace.Secondary.Path == r, "A missing counterpart cleared the other pane.");
        await workspace.ApplyLayoutAsync(linked);
        SmokeAssert(workspace.PairedLocations, "Workspace restore lost the link.");
        SmokeAssert(_navigation.OmnibarInput.Text == "Unfinished draft", "Workspace updates erased an address edit.");
        _commands.PrimaryToolbarPanel.SidebarToggleButton.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
        await SmokeWaitAsync(() => !_navigation.OmnibarFocused && _navigation.OmnibarInput.Text == l, "reset unfinished address after blur");
        workspace.SwapFilePanes();
        SmokeAssert(workspace.PairedLocations && workspace.Primary.Path == r, "Swapping panes did not swap the roots.");
        await workspace.NavigatePaneAsync(PaneId.Secondary, left);
        await workspace.PendingLink;
        SmokeAssert(workspace.Primary.Path == right, "Reverse link failed.");
        await workspace.ApplyLayoutAsync(current);
        SmokeAssert(!workspace.PanesLinked, "Unlinked workspace still had a link.");
        results.Add(new { scenario = "linked-panes", passed = true });
    }

    [DllImport("user32.dll", EntryPoint = "MonitorFromWindow")]
    private static extern nint SmokeDisplay(nint hwnd, uint flags);

    private async Task SmokeClosePickerAsync(ExplorerPane pane, string child)
    {
        var view = new PaneView();
        var host = new Microsoft.UI.Xaml.Window { Content = view };
        var opened = 0;
        var presenter = new BreadcrumbPresenter(view, new PaneView(),
            _ => new BreadcrumbSource(pane, PaneId.Primary, false, true),
            (_, _, _) => { opened++; return Task.CompletedTask; }, _ => { },
            _ => new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Black),
            null, new UiActionRunner((_, _) => { }));
        var closed = false;
        host.Closed += (_, _) => { presenter.Close(); closed = true; };
        try
        {
            host.Activate();
            presenter.Render(PaneId.Primary);
            await SmokeWaitAsync(() => view.BreadcrumbHost.IsLoaded && view.BreadcrumbHost.ActualWidth > 0, "picker host");
            SmokeInvoke(view.BreadcrumbHost.Children.OfType<Button>().Single(b => _navigation.BranchFolder(b.Tag) == pane.Path));
            await SmokeWaitAsync(() => presenter.FolderPicker is { IsOpen: true, Content: FolderBranchPicker { ReadingEnabled: true } },
                "active picker before closing its window");
            var picker = (FolderBranchPicker)presenter.FolderPicker!.Content;
            var queued = picker.QueuedSelection;
            host.Close();
            await SmokeWaitAsync(() => closed, "picker window close");
            queued(child, BranchTarget.Same);
            SmokeAssert(presenter.FolderPicker is null && !picker.ReadingEnabled && opened == 0,
                "A closed window retained its folder picker or accepted a late selection.");
        }
        finally { if (!closed) host.Close(); }
    }

    private async Task SmokeVisitedTabAsync(string root, string path, string tab, List<object> results)
    {
        var workspace = _session.Workspace!;
        var pane = workspace.Primary;
        Button CurrentTab() => (Button)((Panel)_navigation.PrimaryTabHost.Children.OfType<Border>()
            .Single(b => _navigation.TabId(b.Tag) == tab).Child).Children[0];
        var select = CurrentTab();
        var rootButton = _navigation.PrimaryBreadcrumbHost.Children.OfType<Button>().First();
        var sibling = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "Draft photos")).FullName;
        var parent = Path.GetDirectoryName(sibling)!;
        foreach (var name in new[] { "Quick proofs", "Event photos", "Photo credits", "Originals", "Contact sheets" })
            Directory.CreateDirectory(Path.Combine(parent, name));

        async Task<FolderBranchPicker> OpenPickerAsync(string folder, int expected)
        {
            var arrow = _navigation.PrimaryBreadcrumbHost.Children.OfType<Button>().Single(b => _navigation.BranchFolder(b.Tag) == folder);
            SmokeInvoke(arrow);
            await SmokeWaitAsync(() => _navigation.FolderBranch is { IsOpen: true, Content: FolderBranchPicker { ActualHeight: > 0 } },
                "subfolder picker");
            var picker = (FolderBranchPicker)_navigation.FolderBranch!.Content;
            await SmokeWaitWithinAsync(() => Task.FromResult(((ListView)picker.FindName("Choices")).Items.Count == expected),
                TimeSpan.FromSeconds(10), () => $"Folder choices. {((TextBlock)picker.FindName("Status")).Text}");
            return picker;
        }
        var branch = await OpenPickerAsync(parent, 7);
        var choices = (ListView)branch.FindName("Choices");
        SmokeAssert(choices.SelectedItem.ToString()!.Contains("Final photos"), "The current subfolder was not marked.");
        ((TextBox)branch.FindName("Filter")).Text = "photo";
        await SmokeWaitAsync(() => choices.Items.Count == 4, "filter folder choices");
        // RenderTargetBitmap cannot capture a native popup surface. Check
        // the actual controls, including the rendered rows and action area.
        await SmokeWaitWithinAsync(() => Task.FromResult(branch.IsLoaded && choices.ContainerFromIndex(0) is ListViewItem { ActualHeight: > 0 }
            && ((Button)branch.FindName("Go")) is { IsEnabled: true, ActualWidth: > 40 }),
            TimeSpan.FromSeconds(5), () => $"Folder picker usable. Width {branch.ActualWidth}, height {branch.ActualHeight}.");
        ((TextBox)branch.FindName("Filter")).Text = "dRAFt";
        await SmokeWaitAsync(() => choices.Items.Count == 1, "one matching subfolder");
        SmokeInvoke((Button)branch.FindName("Go"));
        await SmokeWaitAsync(() => pane.Path == sibling && !pane.ListingInProgress &&
            _navigation.PrimaryBreadcrumbPath(_navigation.PrimaryBreadcrumbHost.Children.OfType<Button>().Last(b => _navigation.PrimaryBreadcrumbPath(b.Tag) is not null).Tag) == sibling,
            "updated sibling address");
        var final = _navigation.PrimaryBreadcrumbHost.Children.OfType<Button>().Last(b => _navigation.PrimaryBreadcrumbPath(b.Tag) is not null);
        SmokeAssert(ReferenceEquals(select, CurrentTab()) && AutomationProperties.GetName(select) == "Pinned tab Draft photos"
            && Equals(ToolTipService.GetToolTip(select), $"Pinned · {sibling}") && _navigation.DropPathOf(select.Tag) == sibling,
            "The pinned tab failed to follow its current folder.");
        SmokeAssert(ReferenceEquals(rootButton, _navigation.PrimaryBreadcrumbHost.Children.OfType<Button>().First())
            && AutomationProperties.GetName(final) == "Navigate to Draft photos"
            && Equals(ToolTipService.GetToolTip(final), sibling) && _navigation.DropPathOf(final.Tag) == sibling,
            "Breadcrumb actions still targeted the previous folder.");
        var child = Directory.CreateDirectory(Path.Combine(sibling, "Proofs")).FullName;
        await SmokeWaitAsync(() => _navigation.FolderBranch is null, "the previous folder picker to close");
        var tabCount = pane.Tabs.Count;
        var retired = await OpenPickerAsync(sibling, 1);
        var late = retired.QueuedSelection;
        await workspace.NavigatePaneAsync(PaneId.Primary, path);
        await SmokeWaitAsync(() => _navigation.FolderBranch is null && !retired.ReadingEnabled, "picker retirement after navigation");
        await workspace.NavigatePaneAsync(PaneId.Primary, sibling);
        await SmokeWaitAsync(() => pane.Path == sibling && !pane.ListingInProgress, "new visit to the same path");
        var dual = workspace.DualPaneEnabled;
        if (!dual) await workspace.ToggleDualPaneAsync();
        workspace.ActivatePane(PaneId.Primary);
        var switching = await OpenPickerAsync(sibling, 1);
        late(child, BranchTarget.Tab);
        SmokeAssert(switching.ReadingEnabled && pane.Tabs.Count == tabCount, "An earlier visit displaced a newer picker.");
        workspace.ActivatePane(PaneId.Secondary);
        switching.QueuedSelection(child, BranchTarget.Tab);
        await SmokeWaitAsync(() => _navigation.FolderBranch is null && !switching.ReadingEnabled, "picker retirement on pane change");
        SmokeAssert(workspace.ActivePane == PaneId.Secondary && pane.ActiveTabId == tab && pane.Path == sibling && pane.Tabs.Count == tabCount,
            "A late folder choice navigated after the active pane changed.");
        workspace.ActivatePane(PaneId.Primary);
        if (!dual) await workspace.ToggleDualPaneAsync();
        await SmokeClosePickerAsync(pane, child);
        _window.Activate();
        results.Add(new { scenario = "breadcrumb-lifetime", navigation = true, paneSwitch = true, close = true });

        var second = await OpenPickerAsync(sibling, 1);
        SmokeInvoke((Button)second.FindName("NewTab"));
        await SmokeWaitAsync(() => pane.ActiveTabId != tab && !pane.ListingInProgress && pane.Path == child, "folder branch in new tab");
        await SmokeWaitAsync(() => _navigation.FolderBranch is null, "new tab picker to close");
        await workspace.CloseTabAsync(pane.ActiveTabId!, PaneId.Primary);
        await workspace.SwitchToTabAsync(tab, PaneId.Primary);
        await SmokeWaitAsync(() => pane.Path == sibling && !pane.ListingInProgress && CurrentTab() is { IsLoaded: true, ActualWidth: > 0 }, "return to pinned tab");
        results.Add(new { scenario = "breadcrumb-branches", siblings = 7, selected = "Draft photos", newTab = true });

        select = CurrentTab();
        var menu = (MenuFlyout)select.ContextFlyout;
        select.Focus(Microsoft.UI.Xaml.FocusState.Programmatic);
        menu.ShowAt(select);
        await SmokeWaitWithinAsync(() => Task.FromResult(menu.IsOpen), TimeSpan.FromSeconds(8),
            () => $"The pinned tab menu. Active tab {ReferenceEquals(select, CurrentTab())}, loaded {select.IsLoaded}, width {select.ActualWidth}.");
        var duplicate = menu.Items.OfType<MenuFlyoutItem>().Single(item => item.Text == "Duplicate tab");
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(duplicate).GetPattern(PatternInterface.Invoke)).Invoke();
        menu.Hide();
        await SmokeWaitAsync(() => pane.ActiveTabId != tab && !pane.ListingInProgress && pane.Path == sibling,
            "duplicating the new folder from a reused tab");
        await workspace.CloseTabAsync(pane.ActiveTabId!, PaneId.Primary);
        await workspace.SwitchToTabAsync(tab, PaneId.Primary);
        await workspace.NavigatePaneAsync(PaneId.Primary, path);
        results.Add(new { scenario = "visited-tab", passed = true });
    }

    private async Task SmokeWindowTabsAsync(string root, List<object> results)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, "sample work", "Shared projects", "Very long directory with spaces",
            "Photos and archive", "Another department", "2026 · spring", "A folder with quite a long name", "Final photos")).FullName;
        var workspace = _session.Workspace!;
        var first = workspace.Primary.ActiveTabId!;
        await workspace.OpenNewTabAsync(PaneId.Primary, path);
        var tab = workspace.Primary.ActiveTabId!;
        SmokeAssert(workspace.SetTabPinned(tab, PaneId.Primary, true), "Could not pin tab.");
        await workspace.CloseTabAsync(tab, PaneId.Primary);
        SmokeAssert(workspace.Primary.ActiveTabId == tab && workspace.Primary.Tabs[0].Id == tab, "Closed a pinned tab.");
        await Task.Delay(220);
        var crumbs = _navigation.PrimaryBreadcrumbHost.Children.OfType<Button>().ToArray();
        SmokeAssert(_navigation.PrimaryBreadcrumbPath(crumbs.First().Tag) is { } start && PathRules.PathsEqual(start, Path.GetPathRoot(path)!)
            && _navigation.PrimaryBreadcrumbPath(crumbs.Last(b => _navigation.PrimaryBreadcrumbPath(b.Tag) is not null).Tag) is { } end && PathRules.PathsEqual(end, path)
            && crumbs.Any(b => b.Flyout is MenuFlyout { Items.Count: > 0 })
            && _navigation.PrimaryBreadcrumbScroller.ScrollableWidth < 2, "The breadcrumb endpoints did not fit.");
        await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "windows-tabs.png"));
        var parents = crumbs.Single(b => b.Flyout is MenuFlyout);
        var menu = (MenuFlyout)parents.Flyout;
        SmokeInvoke(parents);
        await SmokeWaitAsync(() => menu.IsOpen, "open the hidden breadcrumb parents");
        var entry = menu.Items.OfType<MenuFlyoutItem>().Last();
        var ancestor = _navigation.PrimaryBreadcrumbPath(entry.Tag);
        ((IInvokeProvider)new MenuFlyoutItemAutomationPeer(entry).GetPattern(PatternInterface.Invoke)).Invoke();
        await SmokeWaitAsync(() => workspace.Primary.Path == ancestor && !workspace.Primary.ListingInProgress,
            "select a hidden parent folder");
        await workspace.NavigatePaneAsync(PaneId.Primary, path);
        await SmokeWaitAsync(() => _navigation.PrimaryBreadcrumbHost.Children.OfType<Button>()
            .Any(b => _navigation.BranchFolder(b.Tag) == path), "return from a hidden parent folder");
        await SmokeVisitedTabAsync(root, path, tab, results);
        workspace.SetTabPinned(tab, PaneId.Primary, false);
        Process? child = null;
        var position = _window.AppWindow.Position;
        var size = _window.AppWindow.Size;
        var otherScreen = Environment.GetEnvironmentVariable("SUMAFILE_SMOKE_SECONDARY") == "1";
        try
        {
            if (otherScreen)
            {
                var displays = DisplayArea.FindAll();
                // Some WinRT projections support indexed access but no iterator.
                var area = Enumerable.Range(0, displays.Count).Select(i => displays[i])
                    .FirstOrDefault(a => !a.IsPrimary && a.WorkArea.Width >= 900 && a.WorkArea.Height >= 660)?.WorkArea
                    ?? throw new InvalidOperationException("The desktop test needs a usable secondary monitor.");
                _window.AppWindow.MoveAndResize(new(area.X + 56, area.Y + 60,
                    Math.Min(area.Width - 112, 1050), Math.Min(area.Height - 120, 790)));
                await Task.Delay(300);
                SmokeAssert(!DisplayArea.GetFromWindowId(_window.AppWindow.Id, DisplayAreaFallback.Nearest).IsPrimary,
                    $"The test parent was not on the secondary screen at {area.X}, {area.Y}.");
            }
            await _navigation.OpenWindowAsync(PaneId.Primary, tab, true, p => child = Process.GetProcessById(p.Id));
            SmokeAssert(child is { HasExited: false } && workspace.Primary.Tabs.All(t => t.Id != tab)
                && workspace.Primary.ActiveTabId == first, "Moving a tab failed to open an independent window.");
            child!.Refresh();
            var ownerDisplay = SmokeDisplay(WinRT.Interop.WindowNative.GetWindowHandle(_window), 0);
            var childDisplay = SmokeDisplay(child.MainWindowHandle, 0);
            SmokeAssert(ownerDisplay != 0 && childDisplay == ownerDisplay, "The detached window opened on another monitor.");
            results.Add(new { scenario = "pinned-detachable-tabs", passed = true, otherScreen, x = _window.AppWindow.Position.X });
        }
        finally
        {
            if (child is { HasExited: false })
            {
                child.CloseMainWindow();
                if (!await Task.Run(() => child.WaitForExit(7000))) child.Kill();
            }
            child?.Dispose();
            if (otherScreen)
            {
                _window.AppWindow.MoveAndResize(new(position.X, position.Y, size.Width, size.Height));
                await Task.Delay(200);
            }
        }
    }
}
#endif
