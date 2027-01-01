using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

public class WinUiSourceShapeTests
{
    [Fact]
    public void ServiceJob_DoesNotKillOpenedDocumentsWithTheProcessTree()
    {
        var root = FindRepoRoot();
        var session = File.ReadAllText(Path.Combine(root, "SimpleFile.Core", "BackendSession.cs"));

        Assert.DoesNotContain("entireProcessTree: true", session);
        Assert.Contains("entireProcessTree: false", session);
        Assert.Equal(
            JobObject.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JobObject.JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK,
            JobObject.DefaultLimitFlags);
        Assert.Equal(0u, JobObject.DefaultLimitFlags & JobObject.JOB_OBJECT_LIMIT_BREAKAWAY_OK);
    }

    [Fact]
    public void FilePanes_AcceptClicksAcrossPaneAndRowWhitespace()
    {
        var root = FindRepoRoot();
        var mainWindow = ReadMainWindowSource(Path.Combine(root, "SimpleFile.App"));
        var fileRowView = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "FileRowView.xaml"));

        Assert.Contains("AttachPaneActivationHandlers();", mainWindow);
        Assert.Contains(
            "PrimaryPaneRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPrimaryPanePressed), true);",
            mainWindow);
        Assert.Contains(
            "SecondaryPaneRoot.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnSecondaryPanePressed), true);",
            mainWindow);
        Assert.Contains("HorizontalAlignment=\"Stretch\"", fileRowView);
        Assert.Contains("Background=\"Transparent\"", fileRowView);
    }
    [Fact]
    public void DetailsColumns_UseIndependentPixelWidthsLikeExplorer()
    {
        var root = FindRepoRoot();
        var mainWindow = ReadMainWindowSource(Path.Combine(root, "SimpleFile.App"));
        var fileRowView = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "FileRowView.xaml.cs"));

        Assert.Contains("ColumnResizeTarget", mainWindow);
        Assert.Contains("Size Column to Fit", mainWindow);
        // The column picker: a toggle per column and the presets, on the header's and the list background's menus.
        var picker = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "ColumnPickerView.cs"));
        Assert.Contains("ColumnPickerView.Items(workspace.ColumnsFor(pane)", mainWindow);
        Assert.Contains("new ToggleMenuFlyoutItem", picker);
        Assert.Contains("Text = \"Presets\"", picker);
        Assert.Contains("Text = \"Columns\"", mainWindow);
        Assert.Contains("workspace.SetColumnVisible(", mainWindow);
        var settingsMarkup = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "SettingsWindow.xaml"));
        Assert.Contains("ColumnLayout.PresetLabel(preset)", picker);
        foreach (var key in SimpleFile.Core.ColumnLayout.Presets.Keys)
            Assert.Contains($"Content=\"{SimpleFile.Core.ColumnLayout.PresetLabel(key)}\" Tag=\"{key}\"", settingsMarkup);
        Assert.Contains("workspace.ApplyColumnPreset(", mainWindow);
        Assert.Contains("AppendColumnsMenu(flyout, targetPane);", mainWindow);
        Assert.Contains("Size All Columns to Fit", mainWindow);
        Assert.Contains("OnColumnThumbDoubleTapped", mainWindow);
        Assert.Contains("ColumnLayoutHost.For(", fileRowView);
        Assert.Contains("ColumnLayoutHost.Attach(_workspace.PrimaryColumns, _workspace.SecondaryColumns)", mainWindow);
        var layout = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "WindowLayoutController.cs"));
        Assert.Contains("workspace.ColumnsFor(target.Pane).WidthOf(target.ColumnId)", layout);
        Assert.Contains("drag.Workspace.ColumnsFor(column.Pane).Resize(column.ColumnId, width)", layout);
        Assert.DoesNotContain("resizeId = column.Id == \"name\"", mainWindow);
        Assert.DoesNotContain(
            "? new GridLength(1, GridUnitType.Star)",
            fileRowView.Replace("\r\n", "\n"));
        Assert.Contains("Width = new GridLength(column.Width)", fileRowView);
    }

    [Fact]
    public void RemoteUi_LivesOnlyInTheRemotePlugin()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");

        Assert.False(File.Exists(Path.Combine(appRoot, "RemoteManagerWindow.xaml")));
        Assert.False(File.Exists(Path.Combine(appRoot, "RemoteManagerWindow.xaml.cs")));
        Assert.False(File.Exists(Path.Combine(appRoot, "MainWindow.Remote.cs")));
        Assert.False(File.Exists(Path.Combine(root, "SimpleFile.Core", "RemoteManagerViewModel.cs")));

        var commandRouting = File.ReadAllText(Path.Combine(appRoot, "MainWindow.CommandRouting.cs"));
        Assert.DoesNotContain("ftp-sftp-manager", commandRouting);

        var sidebar = File.ReadAllText(Path.Combine(appRoot, "SidebarView.xaml"));
        Assert.DoesNotContain("Connections", sidebar);
        Assert.DoesNotContain("RemoteProfile", sidebar);

        Assert.DoesNotContain("SettingsRemoteManagerButton", File.ReadAllText(Path.Combine(appRoot, "SettingsWindow.xaml")));

        var transferOptions = File.ReadAllText(Path.Combine(appRoot, "TransferOptionsDialog.cs"));
        var showAsync = Regex.Match(transferOptions, @"public static async Task ShowAsync\(XamlRoot root, ISettingsBackend backend[^)]*\)");
        Assert.True(showAsync.Success, "TransferOptionsDialog.ShowAsync(XamlRoot, ISettingsBackend, ...) was not found");
        Assert.DoesNotContain("remote", showAsync.Value, StringComparison.OrdinalIgnoreCase);

        var protocol = File.ReadAllText(Path.Combine(root, "SimpleFile.Ipc", "Protocol.Generated.cs"));
        Assert.DoesNotContain("\"remote_", protocol);

        // No App, Core or Ipc source names the removed core remote surface.
        var sources = new[] { "SimpleFile.App", "SimpleFile.Core", "SimpleFile.Ipc" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(root, project), "*.*", SearchOption.AllDirectories))
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase))
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase));
        foreach (var path in sources)
        {
            var text = File.ReadAllText(path);
            foreach (var name in new[] { "RemoteManagerWindow", "remote_list_profiles", "ShowRemoteManagerWindow" })
            {
                Assert.False(
                    text.Contains(name, StringComparison.Ordinal)
                        && !IsRemotePluginSmoke(path, name),
                    $"{Path.GetRelativePath(root, path)} still contains {name}");
            }
        }
    }

    // The UI smoke checks the plugin's own window type by its full name, SumaFile.Remote.Views.RemoteManagerWindow.
    private static bool IsRemotePluginSmoke(string path, string name) =>
        name == "RemoteManagerWindow"
        && Path.GetFileName(path) == "UiSmokeDriver.Remote.cs";

    [Fact]
    public void LazyColumns_WinUiWiresTheViewportMenuAndWindowsPropertyReaders()
    {
        // Keep only the App bindings that the headless workspace tests cannot invoke.
        var mainWindow = ReadMainWindowSource(Path.Combine(FindRepoRoot(), "SimpleFile.App"));
        Assert.Contains("ViewportReportDelayMilliseconds = 120", mainWindow);
        Assert.Contains("timer.Interval = TimeSpan.FromMilliseconds(ViewportReportDelayMilliseconds)", mainWindow);
        Assert.Contains("_workspace.ReportViewport(pane, range.First, range.Last);", mainWindow);
        Assert.Contains("CancelViewportReport();", mainWindow);
        Assert.Contains("workspace.FactFallback =", mainWindow);
        Assert.Contains("GetVideoPropertiesAsync()", mainWindow);
        Assert.Contains("GetMusicPropertiesAsync()", mainWindow);
        Assert.Contains("workspace.ReadColumnForFolder(pane, kind)", mainWindow);
        Assert.Contains("workspace.CancelColumnFill(pane)", mainWindow);
        Assert.Contains("workspace.SetLazyColumnMode(", mainWindow);
        Assert.Contains("SetStatusText(fill.StatusText)", mainWindow);
    }

    [Fact]
    public void MainWindow_RefreshesUnknownDrivesOnlyOnDemand()
    {
        var root = FindRepoRoot();
        var mainWindow = ReadMainWindowSource(Path.Combine(root, "SimpleFile.App"));

        Assert.Contains("InitializeAsync(deferInitialNavigation: true)", mainWindow);
        Assert.Contains("QueueDeferredStartupNavigation(_workspace)", mainWindow);
        Assert.Contains("RunDeferredStartupNavigationAsync", mainWindow);
        Assert.Contains("RefreshDriveAsync(row.Path, quiet: true", mainWindow);
        Assert.DoesNotContain("QueueStartupDriveRefresh(_workspace)", mainWindow);
        Assert.DoesNotContain("RefreshStartupDrivesAsync", mainWindow);
        Assert.DoesNotContain("MainWindow.StartupDriveRefresh", mainWindow);
        Assert.DoesNotContain("Task.Delay(TimeSpan.FromMilliseconds(150))", mainWindow);
    }

    [Fact]
    public void MainWindow_WiresOmnibarStatusCenterAndTagNavigation()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var mainWindow = ReadMainWindowSource(appRoot);
        var mainWindowXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        var toolbar = File.ReadAllText(Path.Combine(appRoot, "PrimaryToolbarView.xaml"));
        var sidebar = File.ReadAllText(Path.Combine(appRoot, "SidebarView.xaml"));

        Assert.Contains("x:Name=\"OmnibarBox\"", toolbar);
        Assert.Contains("OnOmnibarModeRequested", mainWindow);
        Assert.Contains("OmnibarIntentParser.Parse", mainWindow);
        Assert.Contains("FocusOmnibar(OmnibarMode.Search)", mainWindow);
        Assert.Contains("FocusOmnibar(OmnibarMode.Navigate)", mainWindow);

        Assert.Contains("x:Name=\"StatusCenterButton\"", mainWindowXaml);
        Assert.Contains("x:Name=\"StatusCenterTaskList\"", mainWindowXaml);
        Assert.Contains("x:Name=\"StatusCenterCancelTransferButton\"", mainWindowXaml);
        Assert.Contains("x:Name=\"StatusCenterClearCompletedButton\"", mainWindowXaml);
        Assert.Contains("StatusCenterFormatter.Format", mainWindow);
        Assert.Contains("StatusCenterRows(snapshot)", mainWindow);
        Assert.Contains("OnStatusCenterTransfersClick", mainWindow);
        Assert.Contains("OnStatusCenterHistoryClick", mainWindow);
        Assert.Contains("OnStatusCenterCancelTransferClick", mainWindow);
        Assert.Contains("OnStatusCenterClearCompletedClick", mainWindow);
        Assert.Contains("FirstCancellableTransfer()", mainWindow);

        Assert.Contains("x:Name=\"TagsSection\"", sidebar);
        Assert.Contains("x:Name=\"TagsCollapseButton\"", sidebar);
        Assert.DoesNotContain("ClearTagFilterButton", sidebar);
        Assert.Contains("OnToggleTags", mainWindow);
        Assert.Contains("_workspace.Settings.TagsCollapsed", mainWindow);
        Assert.Contains("x:Name=\"ShowTagsSwitch\"", File.ReadAllText(Path.Combine(root, "SimpleFile.App", "SettingsWindow.xaml")));
        Assert.Contains("OnTagClicked", mainWindow);
        Assert.Contains("_workspace.SetTagFilter(tag.Id)", mainWindow);
        Assert.Contains("clear-tag-filter", File.ReadAllText(Path.Combine(root, "SimpleFile.Core", "AppCommandCatalog.cs")));
    }

    [Fact]
    public void AllFilePaneGripsFinishOnCancellationAndCaptureLoss()
    {
        var xaml = System.Xml.Linq.XDocument.Load(Path.Combine(FindRepoRoot(), "SimpleFile.App", "MainWindow.xaml"));
        System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var name in new[] { "PaneDivider", "SidebarDivider", "PreviewDivider" })
        {
            var grip = xaml.Descendants().Single(e => (string?)e.Attribute(x + "Name") == name);
            var end = (string?)grip.Attribute("PointerReleased");
            Assert.NotNull(end);
            Assert.Equal(end, (string?)grip.Attribute("PointerCanceled"));
            Assert.Equal(end, (string?)grip.Attribute("PointerCaptureLost"));
        }
    }

    [Fact]
    public void DetailsColumns_UsePaneOwnedHorizontalScrollBarAndRefreshAfterPaneResize()
    {
        var root = FindRepoRoot();
        var mainWindow = ReadMainWindowSource(Path.Combine(root, "SimpleFile.App"));
        var paneView = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PaneView.xaml"));

        Assert.Contains("x:Name=\"PartColumnHeaderViewport\"", paneView);
        Assert.Contains("x:Name=\"PartFileSurface\"", paneView);
        Assert.Contains("x:Name=\"PartColumnHeader\"", paneView);
        Assert.Contains("x:Name=\"PartDetailsFileList\"", paneView);
        Assert.Contains("x:Name=\"PartFileList\"", paneView);
        Assert.Contains("x:Name=\"PartDetailsHorizontalScrollBar\"", paneView);
        var layout = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "WindowLayoutController.cs"));
        foreach (var side in new[] { "Primary", "Secondary" })
        {
            Assert.Contains($"views.{side}.Root.SizeChanged += OnPaneRootSizeChanged", layout);
            Assert.Contains($"views.{side}.DetailsHorizontalScrollChanged += On{side}DetailsHorizontalScrollChanged", layout);
            Assert.Contains($"ApplyFileListSurfaceVisibility(PaneId.{side}", mainWindow);
            Assert.Contains($"ApplyDetailsSurface(_views.{side},", layout);
            Assert.Contains($"RefreshPane(_views.{side})", layout);
        }
        Assert.Contains("return _workspace.ViewFor(pane);", mainWindow);
        Assert.DoesNotContain("viewportWidth < stableDetailsWidth ? \"list\" : \"details\"", layout);
        Assert.Contains("viewport.ActualWidth", layout);
        Assert.Contains("QueuePaneSizeColumnRefresh", layout);
        Assert.Contains("DispatcherQueue.CreateTimer()", layout);
        Assert.Contains("ApplyFileListViewPresentation();", layout);
        Assert.Contains("detailsList.ApplyDetailsLayout", layout);
        Assert.Contains("ApplyDetailsHorizontalOffset", layout);
        Assert.Contains("FileListHorizontalScrollHost.Apply", layout);
        Assert.Contains("view.FileSurface.UpdateLayout()", layout);
        Assert.Contains("view.DetailsFileList.UpdateLayout()", layout);
        Assert.Contains("ResetHiddenListHorizontalScroll(view.FileList)", layout);
        Assert.Contains("scroller.ChangeView(0, null, null, disableAnimation: true)", layout);
        var presentation = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "FileListPresentation.cs"));
        Assert.Contains("ScrollViewer.SetHorizontalScrollMode", presentation);
        Assert.Contains("ScrollMode.Disabled", presentation);
        Assert.Contains("ScrollMode.Disabled", layout);
        Assert.Contains("ScrollBar scrollBar", layout);
        Assert.DoesNotContain("HookFileListColumnScroll", mainWindow);
        Assert.DoesNotContain("PrimaryDetailsScroller", mainWindow);
        Assert.DoesNotContain("SecondaryDetailsScroller", mainWindow);
        Assert.DoesNotContain("PrimaryColumnHeaderScroller", mainWindow);
        Assert.DoesNotContain("SecondaryColumnHeaderScroller", mainWindow);
    }

    [Fact]
    public void DetailsFileList_UsesVirtualizedListViewForSelectionAndRows()
    {
        var root = FindRepoRoot();
        var details = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "DetailsFileListView.cs"));
        var fileRowView = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "FileRowView.xaml.cs"));
        var mainWindow = ReadMainWindowSource(Path.Combine(root, "SimpleFile.App"));

        Assert.Contains("public sealed class DetailsFileListView : UserControl", details);
        Assert.Contains("private readonly ListView _list", details);
        Assert.Contains("ContainerContentChanging", details);
        Assert.Contains("ItemsStackPanel", details);
        Assert.Contains("public void ApplyDetailsLayout", details);
        Assert.Contains("public void ApplyDetailsPresentation", fileRowView);
        Assert.Contains("_explicitColumns", fileRowView);
        Assert.Contains("_explicitHorizontalOffset", fileRowView);
        Assert.Contains("RowFromPoint(Point point)", details);
        Assert.Contains("SelectedRows => _selectedRows.ToArray()", details);
        Assert.Contains("RowsDragStarting", details);
        Assert.DoesNotContain("private readonly StackPanel _rowsHost", details);
        Assert.DoesNotContain("_rowsHost.Children.Clear()", details);
        Assert.DoesNotContain("new FileRowView { Row = row }", details);
        Assert.Contains("PrimaryDetailsFileList.ItemsSource = PrimaryFiles", mainWindow);
        Assert.Contains("SecondaryDetailsFileList.ItemsSource = SecondaryFiles", mainWindow);
        Assert.Contains("SelectedRowsForPane(PaneId pane)", mainWindow);
        Assert.Contains("details.Visibility == Visibility.Visible", mainWindow);
        Assert.Contains("OpenSelectedFile(PaneId pane)", mainWindow);
        Assert.Contains("HoveredFileRow(DragEventArgs e, PaneId pane)", mainWindow);
        Assert.Contains("details.RowFromPoint(e.GetPosition(details))", mainWindow);
    }

    [Fact]
    public void TileLayout_StacksLargeIconsAndKeepsContainerWidthDynamic()
    {
        var root = FindRepoRoot();
        var metrics = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "FileTileLayoutMetrics.cs"));
        var fileRowView = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "FileRowView.xaml.cs"));
        var mainWindow = ReadMainWindowSource(Path.Combine(root, "SimpleFile.App"));
        var presentation = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "FileListPresentation.cs"));
        var app = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "App.xaml"));

        Assert.Contains("StackedIconThreshold = 128", metrics);
        Assert.Contains("ContainerHeightFor", metrics);
        Assert.Contains("UsesStackedLayout", fileRowView);
        Assert.Contains("RebuildStackedTileLayout(iconSize)", fileRowView);
        Assert.Contains("_fileListPresentation.Apply(PrimaryFileList, primaryView, primaryIconSize)", mainWindow);
        Assert.Contains("_fileListPresentation.Apply(SecondaryFileList, secondaryView, secondaryIconSize)", mainWindow);
        Assert.Contains("TileItemStyleFor(iconSize)", presentation);
        Assert.Contains("ContainerWidthFor(normalized)", presentation);
        Assert.Contains("ApplyTileItemsPanelMetrics(list, iconSize)", presentation);
        Assert.Contains("VisualDescendants.Find<ItemsWrapGrid>(list)", presentation);
        Assert.Contains("panel.ItemWidth", presentation);
        Assert.Contains("panel.ItemHeight", presentation);
        Assert.Contains("HorizontalContentAlignment\" Value=\"Left", app);
        Assert.DoesNotContain("<Setter Property=\"Width\" Value=\"236\" />", app);
    }

    [Fact]
    public void MainWindow_SplitsLargeShellSectionsIntoUserControls()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var mainWindowXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        var mainWindowCode = ReadMainWindowSource(appRoot);
        var bridge = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Controls.cs"));

        foreach (var control in new[]
        {
            "SidebarView",
            "PrimaryToolbarView",
            "PaneView",
            "PreviewPaneView",
        })
        {
            Assert.Contains($"<local:{control}", mainWindowXaml);
            Assert.Contains(
                $"x:Class=\"SimpleFile.App.{control}\"",
                File.ReadAllText(Path.Combine(appRoot, $"{control}.xaml")));
        }

        Assert.Contains("AttachControlEvents();", mainWindowCode);
        Assert.Contains("private Grid PrimaryPaneRoot => PrimaryPane.Root;", bridge);
        Assert.Contains("PrimaryToolbarPanel.ToggleSidebar += OnToggleSidebar;", bridge);
        Assert.DoesNotContain("x:Name=\"QuickAccessList\"", mainWindowXaml);
        Assert.DoesNotContain("x:Name=\"PreviewTitle\"", mainWindowXaml);
    }

    [Fact]
    public void OpeningFiles_FlushesPendingIconSizePersistence()
    {
        var root = FindRepoRoot();
        var mainWindow = ReadMainWindowSource(Path.Combine(root, "SimpleFile.App"));
        var commands = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.Commands.cs"));

        Assert.Contains("await SaveViewIconSizeNowAsync();", mainWindow);
        Assert.Contains("SaveViewIconSizeAsync(token, delay: false)", commands);
        Assert.Contains("_viewIconSizeSaveGate.WaitAsync()", commands);
        Assert.Contains("Volatile.Read(ref _viewIconSizeSaveToken)", commands);
    }

    [Fact]
    public void WorkspaceProfiles_AreDiscoverableFromToolbarViewAndOverflow()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var coreRoot = Path.Combine(root, "SimpleFile.Core");
        var toolbar = File.ReadAllText(Path.Combine(appRoot, "PrimaryToolbarView.xaml"));
        var commands = ReadMainWindowSource(appRoot);
        var presenter = File.ReadAllText(Path.Combine(appRoot, "WorkspaceProfilePresenter.cs"));
        var workspace = ReadExplorerWorkspaceSource(coreRoot);
        var profiles = File.ReadAllText(Path.Combine(coreRoot, "WorkspaceProfile.cs"));

        Assert.Contains("WorkspaceProfileButton", toolbar);
        Assert.Contains("WorkspaceProfilesHost", toolbar);
        // 1.0.4: profiles live only behind the Profiles button; the View flyout no longer repeats them.
        Assert.DoesNotContain("ViewProfilesHost", toolbar);
        Assert.DoesNotContain("OnViewSaveProfileClicked", toolbar);
        Assert.Contains("OnWorkspaceProfilesFlyoutOpening", toolbar);
        Assert.Contains("WorkspaceProfileManageButton", toolbar);
        Assert.Contains("RefreshWorkspaceProfilesHostAsync", presenter);
        Assert.DoesNotContain("RefreshViewProfilesHostAsync", presenter);
        Assert.Contains("ProfilePresenter.AppendWorkspaceProfileOverflowMenuAsync", commands);
        Assert.Contains("profile:save", presenter);
        Assert.Contains("ApplyWorkspaceProfileAsync", presenter);
        Assert.Contains("SaveWorkspaceProfileAsync", workspace);
        Assert.Contains("DuplicateWorkspaceProfileAsync", workspace);
        Assert.Contains("ExportWorkspaceProfileAsync", workspace);
        Assert.Contains("workspace-profiles", profiles);
        Assert.Contains("builtin-transfer", profiles);
        Assert.DoesNotContain("SavedLayoutsHost", toolbar);
        Assert.DoesNotContain("ViewSaveLayout", toolbar);
        Assert.DoesNotContain("AppendSavedLayoutOverflowMenuAsync", commands);
        Assert.DoesNotContain("RefreshSavedLayoutsHostAsync", commands);
        Assert.DoesNotContain("layout:save", commands);
    }

    [Fact]
    public void PrimaryToolbar_NewActionIsTemplateMenu()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var coreRoot = Path.Combine(root, "SimpleFile.Core");
        var toolbar = File.ReadAllText(Path.Combine(appRoot, "PrimaryToolbarView.xaml"));
        var toolbarCode = File.ReadAllText(Path.Combine(appRoot, "PrimaryToolbarView.xaml.cs"));
        var mainWindow = ReadMainWindowSource(appRoot);
        var commandRouting = File.ReadAllText(Path.Combine(appRoot, "MainWindow.CommandRouting.cs"));
        var overflow = File.ReadAllText(Path.Combine(coreRoot, "ContextMenuBuilder.cs"));

        Assert.Contains("PrimaryNewButton", toolbar);
        Assert.Contains("Tag=\"new:folder\"", toolbar);
        Assert.Contains("Tag=\"new:text\"", toolbar);
        Assert.Contains("Tag=\"new:empty\"", toolbar);
        Assert.Contains("Tag=\"new:shortcut\"", toolbar);
        Assert.DoesNotContain("Tag=\"new:markdown\"", toolbar);
        Assert.DoesNotContain("Tag=\"new:json\"", toolbar);
        Assert.DoesNotContain("PrimaryNewFileButton", toolbar);
        Assert.DoesNotContain("PrimaryNewFolderButton", toolbar);
        Assert.Contains("PrimaryNewItemRequested", toolbarCode);
        Assert.Contains("RunNewItemCommandAsync", mainWindow);
        Assert.Contains("NewItemTemplate.TextFile", commandRouting);
        Assert.Contains("PromptAndCreateShortcut", commandRouting);
        Assert.Contains("overflow-new", overflow);
    }

    [Fact]
    public void FolderViewSettings_AreDiscoverableFromViewOptions()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var coreRoot = Path.Combine(root, "SimpleFile.Core");
        var toolbar = File.ReadAllText(Path.Combine(appRoot, "PrimaryToolbarView.xaml"));
        var commands = ReadMainWindowSource(appRoot);
        var workspace = ReadExplorerWorkspaceSource(coreRoot);
        var settingsStore = File.ReadAllText(Path.Combine(coreRoot, "WorkspaceSettingsStore.cs"));
        var folderViews = File.ReadAllText(Path.Combine(coreRoot, "FolderViewSettings.cs"));

        // 1.0.4: one "Remember this view for" dropdown replaces the three "Use ..." buttons.
        Assert.Contains("ViewRememberScopeBox", toolbar);
        Assert.Contains("Header=\"Remember this view for\"", toolbar);
        Assert.Contains("Content=\"Everywhere\"", toolbar);
        Assert.Contains("Content=\"This folder\"", toolbar);
        Assert.Contains("Content=\"This folder and subfolders\"", toolbar);
        Assert.Contains("Click=\"OnViewRememberClicked\"", toolbar);
        Assert.DoesNotContain("ViewUseGloballyButton", toolbar);
        Assert.DoesNotContain("Save view defaults", toolbar);
        Assert.Contains("Current view options", toolbar);
        Assert.Contains("SaveFolderViewSettingsFromFlyoutAsync", commands);
        Assert.Contains("ActiveSearchQuery", commands);
        Assert.DoesNotContain("SearchTextBoxFor", commands);
        Assert.Contains("EffectiveFolderViewRuleFor", workspace);
        Assert.Contains("FolderViewSettingsDocument.SettingsKey", settingsStore);
        Assert.Contains("StableKeyFromPath", folderViews);
    }

    [Fact]
    public void ShortcutEditor_UsesRuntimeShortcutRegistry()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var settingsXaml = File.ReadAllText(Path.Combine(appRoot, "SettingsWindow.xaml"));
        var settingsCode = ReadSettingsWindowSource(appRoot);
        var mainWindowXaml = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml"));
        var mainWindowCode = ReadMainWindowSource(appRoot);
        var shortcutBinder = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Shortcuts.cs"));

        Assert.Contains("ShortcutRecorderBox", settingsXaml);
        Assert.Contains("ShortcutImportButton", settingsXaml);
        Assert.Contains("ShortcutExportButton", settingsXaml);
        Assert.Contains("OnShortcutRecorderKeyDown", settingsCode);
        Assert.Contains("KeyboardShortcutExportDocument.FromJson", settingsCode);
        Assert.Contains("ApplyKeyboardShortcuts();", mainWindowCode);
        Assert.Contains("KeyboardShortcutMap.EffectiveShortcuts", shortcutBinder);
        Assert.Contains("<Window", settingsXaml);
        Assert.Contains("x:Class=\"SimpleFile.App.SettingsWindow\"", settingsXaml);
        Assert.Contains("<NavigationView", settingsXaml);
        Assert.Contains("SettingsNavigation", settingsCode);
        Assert.Contains("SecondaryWindowChrome.Apply(this, \"Settings\"", settingsCode);
        Assert.Contains("SettingsWindow.SettingsState.cs", Directory.EnumerateFiles(appRoot, "SettingsWindow*.cs").Select(Path.GetFileName));
        Assert.Contains("SettingsWindow.Tools.cs", Directory.EnumerateFiles(appRoot, "SettingsWindow*.cs").Select(Path.GetFileName));
        Assert.DoesNotContain("GetSettingOrDefaultAsync", settingsCode);
        Assert.DoesNotContain("ContentDialogMaxWidth", settingsXaml);
        Assert.DoesNotContain("Width=\"760\"", settingsXaml);
        Assert.Contains("HorizontalScrollMode=\"Disabled\"", settingsXaml);
        Assert.Contains("<ColumnDefinition Width=\"300\" />", settingsXaml);
        Assert.DoesNotContain("Remapping is not available yet", settingsXaml);
        Assert.DoesNotContain("<Grid.KeyboardAccelerators>", mainWindowXaml);
    }

    [Fact]
    public void GitUi_StaysOutOfTheHost()
    {
        // Phase 4 moved Git to the com.sumafile.git plugin. Its "complete disable" is
        // pinned by behaviour tests (GitWorkbenchControllerTests and the Task 16 smoke),
        // not by core source shape.
        var root = FindRepoRoot();
        string[] forbidden =
        [
            "GitWorkbench",
            "EnableGitIntegration",
            "GitText",
            "ctx-git-",
            "\"git-panel\"",
            "GitRepositoryStatus",
            "GetGitRepositoryStatusAsync",
        ];
        var offenders = new List<string>();
        foreach (var project in new[] { "SimpleFile.App", "SimpleFile.Core", "SimpleFile.Ipc" })
        {
            var projectRoot = Path.Combine(root, project);
            foreach (var file in Directory.EnumerateFiles(projectRoot, "*.*", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(projectRoot, file);
                var firstSegment = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (firstSegment is "bin" or "obj"
                    || file.EndsWith(".Generated.cs", StringComparison.Ordinal)
                    || !(file.EndsWith(".cs", StringComparison.Ordinal) || file.EndsWith(".xaml", StringComparison.Ordinal)))
                {
                    continue;
                }

                var text = File.ReadAllText(file);
                offenders.AddRange(forbidden
                    .Where(token => text.Contains(token, StringComparison.Ordinal))
                    .Select(token => $"{project}/{relative.Replace('\\', '/')}: {token}"));
            }
        }

        Assert.True(offenders.Count == 0, "Core still carries Git UI:\n" + string.Join("\n", offenders));

        var mainWindowXaml = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.xaml"));
        Assert.DoesNotContain("GitPanel", mainWindowXaml);
        Assert.DoesNotContain("GitToggleButton", mainWindowXaml);
    }

    [Fact]
    [Trait("Category", "PluginSource")]
    public void GitUi_WorkbenchBelongsToThePlugin()
    {
        Assert.True(
            File.Exists(Path.Combine(PluginTestInputs.SourceRoot, "plugins", "git", "ui", "SumaFile.Git", "Views", "GitWorkbenchPanel.cs")),
            "The Git workbench must live in the Git plugin.");
    }

    [Fact]
    public void ThemeChrome_FollowsWindowsDefaultAndAvoidsStaticSfBrushes()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var settingsXaml = File.ReadAllText(Path.Combine(appRoot, "SettingsWindow.xaml"));
        var mainWindowCode = ReadMainWindowSource(appRoot);
        var commands = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Commands.cs"));
        var fileRows = File.ReadAllText(Path.Combine(appRoot, "FileRowView.xaml.cs"));
        var preview = ReadPreviewPresenterSource(appRoot);
        var themeResources = File.ReadAllText(Path.Combine(appRoot, "ThemeResourceLookup.cs"));

        Assert.Contains("<ComboBoxItem Content=\"Windows default\" Tag=\"System\" />", settingsXaml);
        Assert.Contains("<ComboBoxItem Content=\"Dark\" Tag=\"Dark\" />", settingsXaml);
        Assert.Contains("<ComboBoxItem Content=\"Light\" Tag=\"Light\" />", settingsXaml);

        Assert.Contains("\"light\" => ElementTheme.Light", commands);
        Assert.Contains("RootGrid.ActualThemeChanged += OnRootActualThemeChanged;", mainWindowCode);
        Assert.Contains("private ElementTheme? _appliedTheme", mainWindowCode);
        Assert.Contains("if (_appliedTheme == next && RootGrid.RequestedTheme == next)", commands);
        Assert.Contains("RefreshGeneratedThemeResources", commands);
        Assert.Contains("ThemeResourceLookup.Brush(RootGrid, key)", mainWindowCode);
        Assert.Contains("ThemeResourceLookup.Brush(this, key)", fileRows);
        Assert.Contains("ThemeResourceLookup.Brush(_metadataRows, key)", preview);
        Assert.Contains("appResources.ThemeDictionaries.TryGetValue(themeKey", themeResources);

        var staleBrushReferences = Directory
            .EnumerateFiles(appRoot, "*.xaml")
            .SelectMany(file => File.ReadLines(file).Select((line, index) => new { file, line, index }))
            .Where(item => Regex.IsMatch(item.line, "\\{StaticResource Sf[A-Za-z]+Brush\\}"))
            .Select(item => $"{Path.GetFileName(item.file)}:{item.index + 1}: {item.line.Trim()}")
            .ToList();
        Assert.Empty(staleBrushReferences);
    }

    [Fact]
    public void CreateArchiveDialog_UsesCapabilitiesAndDoesNotOfferRarCreation()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var dialogXaml = File.ReadAllText(Path.Combine(appRoot, "CreateArchiveDialog.xaml"));
        var dialogCode = File.ReadAllText(Path.Combine(appRoot, "CreateArchiveDialog.xaml.cs"));
        var dialogService = File.ReadAllText(Path.Combine(appRoot, "FileOperationDialogService.cs"));

        Assert.DoesNotContain("RAR (.rar)", dialogXaml);
        Assert.Contains("SetArchiveFormats", dialogCode);
        Assert.Contains("capabilities.Where(format => format.CanCreate)", dialogCode);
        Assert.Contains("GetArchiveCapabilitiesAsync", dialogService);
        // 7z is offered only when the service reports a plugin engine that can create it.
        Assert.DoesNotContain("Format = \"7z\"", dialogCode);
    }

    [Fact]
    public void SettingsArchiveSupport_IsBuiltFromCapabilities()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var settingsXaml = File.ReadAllText(Path.Combine(appRoot, "SettingsWindow.xaml"));
        var tools = File.ReadAllText(Path.Combine(appRoot, "SettingsWindow.Tools.cs"));

        Assert.DoesNotContain("7z, and RAR extraction are handled by SumaFile", settingsXaml);
        Assert.Contains("ZIP, TAR and TAR.GZ are built in. RAR archives can be listed and extracted but not created.", settingsXaml);
        Assert.Contains("x:Name=\"ArchivePluginFormatsText\"", settingsXaml);
        Assert.Contains("GetArchiveCapabilitiesAsync", tools);
        Assert.Contains("ArchivePluginFormatsText.Text", tools);
        Assert.Contains("archives: {", tools);
        Assert.Contains("\"unavailable\"", tools);
    }

    [Fact]
    public void MainWindow_RefreshesArchiveCapabilitiesOnPluginChangesAndReconnect()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var plugins = File.ReadAllText(Path.Combine(appRoot, "PluginIntegrationController.cs"));
        var transfers = File.ReadAllText(Path.Combine(appRoot, "MainWindow.ArchiveTransfers.cs"));
        var mainWindow = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));

        var changedStart = plugins.IndexOf("private void OnPluginsChanged(", StringComparison.Ordinal);
        Assert.True(changedStart >= 0, "OnPluginsChanged not found");
        var changedEnd = plugins.IndexOf("\n    private ", changedStart + 1, StringComparison.Ordinal);
        var changedBody = changedEnd < 0 ? plugins[changedStart..] : plugins[changedStart..changedEnd];
        Assert.Contains("RefreshArchiveCapabilitiesAsync()", changedBody);

        Assert.Contains("private async Task RefreshArchiveCapabilitiesAsync()", transfers);
        Assert.Contains("GetArchiveCapabilitiesAsync(", transfers);
        Assert.Contains("ArchivePaths.SetEngineFormats(", transfers);
        Assert.Contains("RefreshArchivePanesAsync(", transfers);
        Assert.Contains("AppendPluginLog(", transfers);

        // At startup, once the workspace has loaded.
        var connectStart = mainWindow.IndexOf("private async Task ConnectAsync(", StringComparison.Ordinal);
        Assert.True(connectStart >= 0, "ConnectAsync not found");
        var connectEnd = mainWindow.IndexOf("\n    private ", connectStart + 1, StringComparison.Ordinal);
        var connect = connectEnd < 0 ? mainWindow[connectStart..] : mainWindow[connectStart..connectEnd];
        var initialized = connect.IndexOf("OnPluginWorkspaceInitialized();", StringComparison.Ordinal);
        Assert.True(initialized >= 0, "OnPluginWorkspaceInitialized call not found");
        Assert.True(
            connect.IndexOf("RefreshArchiveCapabilitiesAsync()", initialized, StringComparison.Ordinal) > initialized,
            "the startup refresh must follow OnPluginWorkspaceInitialized");

        // WorkspaceConnectionTests covers dispatch order and subscription lifetimes.
        var replacement = MethodBody(mainWindow, "private void OnClientReplaced()");
        Assert.Contains("RefreshArchiveCapabilitiesAsync()", replacement);
    }

    [Fact]
    public void AllArchiveOperations_UseTransfersRowsAndSupportCancel()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var dialogs = File.ReadAllText(Path.Combine(appRoot, "FileOperationDialogService.cs"));
        var transfer = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Transfer.cs"));
        var archiveTransfers = File.ReadAllText(Path.Combine(appRoot, "MainWindow.ArchiveTransfers.cs"));
        var mainWindow = File.ReadAllText(Path.Combine(appRoot, "MainWindow.xaml.cs"));

        static string Body(string source, string signature)
        {
            var start = source.IndexOf(signature, StringComparison.Ordinal);
            Assert.True(start >= 0, $"{signature} not found");
            var end = source.IndexOf("\n    private ", start + 1, StringComparison.Ordinal);
            var publicEnd = source.IndexOf("\n    public ", start + 1, StringComparison.Ordinal);
            if (publicEnd >= 0 && (end < 0 || publicEnd < end))
            {
                end = publicEnd;
            }

            return end < 0 ? source[start..] : source[start..end];
        }

        static void AssertTrackedBeforeModal(string body, string call)
        {
            var enqueue = body.IndexOf("nqueueArchiveTransfer(", StringComparison.Ordinal);
            var tracked = body.IndexOf(call, StringComparison.Ordinal);
            // Quick extract also has a cancellable read-only listing before the transfer.
            var modal = body.LastIndexOf("DialogHost.RunWithProgressAsync(", StringComparison.Ordinal);
            Assert.DoesNotContain("ArchivePaths.IsEngineArchive(", body);
            Assert.True(enqueue >= 0 && tracked > enqueue && modal > tracked,
                $"Expected all archive formats to enqueue {call} before the fallback");
            Assert.True(body.LastIndexOf(call, StringComparison.Ordinal) > modal, "The fallback must also support cancellation.");
        }

        Assert.Contains("Func<ArchiveTransferRequest, TransferOperationViewModel?> enqueueArchiveTransfer", dialogs);
        AssertTrackedBeforeModal(Body(dialogs, "public async Task CreateArchiveAsync("), "CreateArchiveTrackedAsync(");
        AssertTrackedBeforeModal(Body(dialogs, "private async Task ShowExtractDialogAsync("), "review.ExtractAsync(");
        AssertTrackedBeforeModal(Body(transfer, "private async Task ExtractSelectedArchiveAsync("), "review.ExtractAsync(");
        var review = File.ReadAllText(Path.Combine(root, "SimpleFile.Core", "ArchiveReview.cs"));
        Assert.Contains("operations.ExtractArchiveTrackedAsync(", review);
        Assert.Contains("FileRevision.Require(Info.Path, _revision)", review);
        Assert.Contains("$\"Creating {", dialogs);
        Assert.Contains("$\"Extracting {", dialogs);

        // The row: an external Transfers row with byte progress, the operation id and a pane refresh on success.
        Assert.Contains("internal sealed record ArchiveTransferRequest(", archiveTransfers);
        var enqueueBody = Body(archiveTransfers, "internal TransferOperationViewModel? EnqueueArchiveTransfer(");
        Assert.Contains(".EnqueueExternal(", enqueueBody);
        Assert.Contains("new Progress<ProgressUpdate>(", enqueueBody);
        Assert.Contains(".ApplyProgress", enqueueBody);
        Assert.Contains(".SetOperationId(", enqueueBody);
        Assert.Contains("RefreshAffectedPanesAsync(", enqueueBody);

        // MainWindow passes the delegate to the dialog service.
        var ctor = mainWindow.IndexOf("new FileOperationDialogService(", StringComparison.Ordinal);
        Assert.True(ctor >= 0, "FileOperationDialogService construction not found");
        var ctorEnd = mainWindow.IndexOf(");", ctor, StringComparison.Ordinal);
        Assert.Contains("EnqueueArchiveTransfer", mainWindow[ctor..ctorEnd]);
    }

    [Fact]
    public void PreviewPane_UsesPathBackedPdfAndMediaControls()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var coreRoot = Path.Combine(root, "SimpleFile.Core");
        var pane = File.ReadAllText(Path.Combine(appRoot, "PreviewPaneView.xaml"));
        var presenter = ReadPreviewPresenterSource(appRoot);
        var mainWindow = ReadMainWindowSource(appRoot);
        var thumbnailHost = File.ReadAllText(Path.Combine(appRoot, "FileListThumbnailHost.cs"));
        var inspectionDetails = File.ReadAllText(Path.Combine(coreRoot, "InspectionDetails.cs"));
        var backendPreview = File.ReadAllText(Path.Combine(root, "..", "crates", "simplefile-core", "src", "preview.rs"));

        foreach (var file in new[]
        {
            "PreviewPresenter.Rendering.cs",
            "PreviewPresenter.Image.cs",
            "PreviewPresenter.Media.cs",
            "PreviewPresenter.Video.cs",
            "PreviewPresenter.Html.cs",
            "PreviewPresenter.Metadata.cs",
            "PreviewPresenter.Comparison.cs",
        })
        {
            Assert.True(File.Exists(Path.Combine(appRoot, file)), $"{file} should keep PreviewPresenter split by concern.");
        }

        Assert.Contains("<WebView2", pane);
        Assert.Contains("<MediaPlayerElement", pane);
        Assert.Contains("PreviewRenderHtmlCheckBox", pane);
        Assert.Contains("PreviewVideoPlaybackCheckBox", pane);
        Assert.Contains("PreviewVideoFramePresetOptions", pane);
        Assert.Contains("TryRenderTextPreview", presenter);
        Assert.Contains("TryRenderImagePreviewAsync", presenter);
        Assert.Contains("TryRenderPdfPreview", presenter);
        Assert.Contains("TryRenderMediaPreview", presenter);
        Assert.Contains("TryRenderHtmlPreview", presenter);
        Assert.Contains("EnsureCoreWebView2Async", presenter);
        Assert.Contains("TryRenderVideoPosterPreview", presenter);
        Assert.Contains("PreviewCapabilities.ShouldRenderHtml", presenter);
        Assert.Contains("PreviewCapabilities.ShouldPreviewVideo", presenter);
        Assert.Contains("MediaFolder.IsVideo(path)", presenter);
        Assert.Contains("SetVideoFramePreference", presenter);
        Assert.Contains("MetadataSections", presenter);
        Assert.Contains("MediaFolder.IsVideo(extension)", thumbnailHost);
        // Which files get Windows' thumbnail is ThumbnailRouting's rule; the host asks it.
        var thumbnailRouting = File.ReadAllText(Path.Combine(coreRoot, "ThumbnailRouting.cs"));
        Assert.Contains("ThumbnailRouting.CanUseWindowsThumbnail(extension)", thumbnailHost);
        Assert.Contains("PhotoFolder.IsImage", thumbnailRouting);
        Assert.Contains("MediaFolder.IsVideo", thumbnailRouting);
        Assert.Contains("MaxInFlightThumbnails", thumbnailHost);
        Assert.Contains("InFlight.Count >= MaxInFlightThumbnails", thumbnailHost);
        Assert.Contains("MediaFolder.IsMediaFolder", mainWindow);
        Assert.Contains("TryCreatePathBackedPreview", File.ReadAllText(Path.Combine(appRoot, "QuickLookPresenter.cs")));
        Assert.Contains("InspectionDetails", presenter);
        Assert.Contains("InspectionDetails", File.ReadAllText(Path.Combine(appRoot, "PropertiesPresenter.cs")));
        Assert.Contains("FolderMetricRows", inspectionDetails);
        Assert.Contains("ChecksumsText", inspectionDetails);
        Assert.DoesNotContain("const PDF_MAX", backendPreview);

        var renderer = File.ReadAllText(Path.Combine(coreRoot, "PreviewHtmlRenderer.cs"));
        var capabilities = File.ReadAllText(Path.Combine(coreRoot, "PreviewCapabilities.cs"));
        var pathSupport = File.ReadAllText(Path.Combine(coreRoot, "PreviewPathSupport.cs"));

        Assert.Contains("Content-Security-Policy", renderer);
        Assert.Contains("MarkdownPipelineBuilder", renderer);
        Assert.Contains("UseAdvancedExtensions", renderer);
        Assert.Contains("DisableHtml", renderer);
        Assert.Contains("RenderMarkdown", renderer);
        Assert.Contains("SanitizeHtmlFragment", renderer);
        Assert.Contains("RenderableHtml", capabilities);
        Assert.Contains("PreviewVideoPlaybackEnabled", capabilities);
        Assert.Contains("IsImagePreviewType", pathSupport);
    }

    [Fact]
    public void ManualParityRows_HaveFocusedGuardsForPreviewPropertiesPathAndCancellation()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var testsRoot = Path.Combine(root, "SimpleFile.Tests");
        var pathEdit = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Path.cs"));
        var commands = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Commands.cs"));
        var commandRouting = File.ReadAllText(Path.Combine(appRoot, "MainWindow.CommandRouting.cs"));
        var shortcuts = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Shortcuts.cs"));
        var inspectionDialogs = File.ReadAllText(Path.Combine(appRoot, "MainWindow.InspectionDialogs.cs"));
        var previewPane = File.ReadAllText(Path.Combine(appRoot, "PreviewPaneView.xaml"));
        var previewPresenter = ReadPreviewPresenterSource(appRoot);
        var fileOperationTests = File.ReadAllText(Path.Combine(testsRoot, "FileOperationServiceTests.cs"));
        var viewModelTests = File.ReadAllText(Path.Combine(testsRoot, "ViewModelCutoverTests.cs"));
        var pathTests = File.ReadAllText(Path.Combine(testsRoot, "PathCompletionTests.cs"));
        var inspectionTests = File.ReadAllText(Path.Combine(testsRoot, "InspectionDetailsTests.cs"));

        Assert.Contains("HandlePathKey", pathEdit);
        Assert.Contains("VirtualKey.Escape", pathEdit);
        Assert.Contains("VirtualKey.Enter", pathEdit);
        Assert.Contains("NavigatePaneAsync(pane, path)", pathEdit);
        Assert.Contains("Suggest_DeduplicatesAndCapsPathEditCandidates", pathTests);

        Assert.Contains("ShowPropertiesAsync", inspectionDialogs);
        var properties = File.ReadAllText(Path.Combine(appRoot, "PropertiesPresenter.cs"));
        Assert.Contains("GetEntryInfoAsync", properties);
        Assert.Contains("GetFileMetadataAsync", properties);
        Assert.Contains("ComputeChecksumAsync", properties);
        Assert.Contains("PropertiesRows_LabelsRecycleBinSymlinkAsOriginalLocation", inspectionTests);

        Assert.Contains("<WebView2", previewPane);
        Assert.Contains("<MediaPlayerElement", previewPane);
        Assert.Contains("PreviewRenderHtmlCheckBox", previewPane);
        Assert.Contains("PreviewVideoPlaybackCheckBox", previewPane);
        Assert.Contains("TryRenderTextPreview", previewPresenter);
        Assert.Contains("TryRenderImagePreviewAsync", previewPresenter);
        Assert.Contains("TryRenderPdfPreview", previewPresenter);
        Assert.Contains("TryRenderMediaPreview", previewPresenter);
        Assert.Contains("TryRenderHtmlPreview", previewPresenter);
        Assert.Contains("MetadataSections", previewPresenter);
        Assert.Contains("MetadataSections_GroupsAudioForPreviewPane", inspectionTests);
        Assert.Contains("MetadataSections_GroupsDataAndArchiveDetails", inspectionTests);
        Assert.Contains("MetadataSections_GroupsDocumentCountsAndTruncation", inspectionTests);
        Assert.Contains("OnTogglePreview", commands);
        Assert.Contains("TogglePreviewPaneAsync", shortcuts);
        Assert.Contains("[\"preview\"]", commandRouting);
        Assert.Contains("ShowQuickLookAsync", inspectionDialogs);
        Assert.Contains("[\"quick-look\"]", commandRouting);

        Assert.Contains("CancelOperationAsync_CallsNamedIpcCancel", fileOperationTests);
        Assert.Contains("CalculateFolderSizeAsync_CancellationSendsBackendCancel", fileOperationTests);
        Assert.Contains("SearchViewModel_CancelActiveAsyncCancelsBackendSearch", viewModelTests);
        var transferManagerTests = File.ReadAllText(Path.Combine(testsRoot, "TransferManagerViewModelTests.cs"));
        Assert.Contains("Cancel_ExternalOperationCancelsItsRunner", transferManagerTests);
    }

    [Fact]
    public void GodObjectRefactors_KeepLargeWorkflowsBehindFocusedSplitPoints()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var coreRoot = Path.Combine(root, "SimpleFile.Core");
        var repoRoot = Path.GetFullPath(Path.Combine(root, ".."));
        var commands = File.ReadAllText(Path.Combine(appRoot, "MainWindow.Commands.cs"));
        var commandRouting = File.ReadAllText(Path.Combine(appRoot, "MainWindow.CommandRouting.cs"));
        var dialogService = File.ReadAllText(Path.Combine(appRoot, "FileOperationDialogService.cs"));
        var scanDialogHost = File.ReadAllText(Path.Combine(appRoot, "FileOperationDialogService.Scans.cs"));
        var workspace = File.ReadAllText(Path.Combine(coreRoot, "ExplorerWorkspace.cs"));
        var profileService = File.ReadAllText(Path.Combine(coreRoot, "WorkspaceProfileService.cs"));
        var legacyLayoutDocument = File.ReadAllText(Path.Combine(coreRoot, "SavedWorkspaceLayout.cs"));
        var facades = File.ReadAllText(Path.Combine(coreRoot, "FileOperationFacades.cs"));
        var fileOperationService = File.ReadAllText(Path.Combine(coreRoot, "FileOperationService.cs"));
        var rustFileOps = File.ReadAllText(Path.Combine(repoRoot, "crates", "simplefile-core", "src", "file_ops.rs"));
        var rustProgress = File.ReadAllText(Path.Combine(repoRoot, "crates", "simplefile-service", "src", "progress.rs"));

        Assert.Contains("CommandDispatcher", commandRouting);
        Assert.Contains("CreateAppCommandHandlers", commandRouting);
        Assert.DoesNotContain("private async Task RunAppCommandAsync", commands);

        Assert.Contains("interface IScanDialog", scanDialogHost);
        Assert.Contains("RunScanDialogAsync", scanDialogHost);
        Assert.Contains("RunScanDialogAsync", dialogService);

        Assert.Contains("WorkspaceProfileService _profiles", workspace);
        Assert.DoesNotContain("SavedWorkspaceLayoutService", workspace);
        Assert.DoesNotContain("_savedLayouts", workspace);
        Assert.True(File.ReadAllLines(Path.Combine(coreRoot, "ExplorerWorkspace.cs")).Length <= 200);
        foreach (var controllerFile in new[]
                 {
                     "ClosedTabController.cs",
                     "DriveController.cs",
                     "DualPaneTabController.cs",
                     "FolderTreeController.cs",
                     "FolderViewController.cs",
                     "OperationLogController.cs",
                     "PlacesController.cs",
                     "WorkspaceFileOpsController.cs",
                     "WorkspaceLayoutController.cs",
                     "WorkspaceNavigationController.cs",
                     "WorkspaceSelectionController.cs",
                     "WorkspaceTagController.cs",
                 })
        {
            Assert.True(
                File.Exists(Path.Combine(coreRoot, "WorkspaceControllers", controllerFile)),
                $"Expected {controllerFile} in SimpleFile.Core/WorkspaceControllers/.");
        }

        Assert.Contains("internal sealed class WorkspaceProfileService", profileService);
        Assert.Contains("SavedWorkspaceLayoutsDocument", legacyLayoutDocument);
        Assert.Contains("WorkspaceProfilesDocument.FromLegacyLayouts", profileService);
        Assert.False(File.Exists(Path.Combine(coreRoot, "SavedWorkspaceLayoutService.cs")));

        Assert.Contains("interface ISettingsBackend", facades);
        Assert.DoesNotContain("interface IFileOperationBackend", facades);
        Assert.DoesNotContain("interface ITagBackend", facades);
        Assert.DoesNotContain("interface ISmartFolderBackend", facades);
        Assert.Contains("ISettingsBackend", fileOperationService);
        Assert.Contains("RunJournaledScanAsync", fileOperationService);

        Assert.Contains("mod folder_metrics;", rustFileOps);
        Assert.Contains("mod metadata_preserve;", rustFileOps);
        Assert.Contains("mod registry;", rustProgress);
        Assert.Contains("mod plan;", rustProgress);
        Assert.Contains("mod reporting;", rustProgress);
        Assert.Contains("mod execute;", rustProgress);
        Assert.Contains("pub use registry::OperationRegistry;", rustProgress);
        Assert.True(File.Exists(Path.Combine(repoRoot, "crates", "simplefile-service", "src", "progress", "plan.rs")));
        Assert.True(File.Exists(Path.Combine(repoRoot, "crates", "simplefile-service", "src", "progress", "reporting.rs")));
        Assert.True(File.Exists(Path.Combine(repoRoot, "crates", "simplefile-service", "src", "progress", "execute.rs")));
    }

    [Fact]
    public void DuplicateChecker_OffersPermanentDeleteFallbackWhenTrashIsUnavailable()
    {
        var root = FindRepoRoot();
        var dialogService = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "FileOperationDialogService.cs"));

        Assert.Contains(
            "catch (IpcException ipcException) when (FileOperationService.IsTrashUnavailable(ipcException))",
            dialogService);
        Assert.Contains(
            "PromptPermanentDeleteAfterTrashUnavailableAsync(trash, workspace, ipcException, token,",
            dialogService);
    }

    [Fact]
    public void AdvancedRename_PushesUndoEntryAfterBatchRename()
    {
        var root = FindRepoRoot();
        var transfer = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.Transfer.cs"));

        Assert.Contains("var renamed = await fileOps.BatchRenameAsync(requests, utilityCts.Token);", transfer);
        var snapshot = transfer.IndexOf("var previous = await workspace.Undo.CapturePreviousAsync(requests.Select", StringComparison.Ordinal);
        var commit = transfer.IndexOf("var renamed = await fileOps.BatchRenameAsync(requests, utilityCts.Token);", StringComparison.Ordinal);
        var receipt = transfer.IndexOf("workspace.Undo.PushRename(requests.Select(request => request.Path).ToArray(), renamed, fileOps, previous);", StringComparison.Ordinal);
        Assert.True(snapshot >= 0 && snapshot < commit && commit < receipt);
    }

    [Fact]
    public void ServiceSession_SpawnsThumbnailPreviewJobs()
    {
        var root = FindRepoRoot();
        var session = File.ReadAllText(Path.Combine(root, "..", "crates", "simplefile-service", "src", "session", "mod.rs"));
        var jobs = File.ReadAllText(Path.Combine(root, "..", "crates", "simplefile-service", "src", "session", "jobs.rs"));
        var normalizedSession = session.Replace("\r\n", "\n");

        Assert.Contains("spawn_generate_thumbnail(", normalizedSession);
        Assert.Contains("spawn_generate_thumbnails(", normalizedSession);
        Assert.DoesNotContain("Dispatch::GenerateThumbnail { id, path, size } => {\n                generate_thumbnail_and_reply(", normalizedSession);
        Assert.DoesNotContain("Dispatch::GenerateThumbnails { id, paths, size } => {\n                generate_thumbnails_and_reply(", normalizedSession);
        Assert.Contains("pub(super) fn spawn_generate_thumbnail", jobs);
        Assert.Contains("pub(super) fn spawn_generate_thumbnails", jobs);
        Assert.Contains("tokio::spawn(async move", jobs);
    }

    [Fact]
    public void CompareDialog_RendersBinaryComparisonRows()
    {
        var root = FindRepoRoot();
        var presenter = ReadPreviewPresenterSource(Path.Combine(root, "SimpleFile.App"));
        var models = File.ReadAllText(Path.Combine(root, "SimpleFile.Ipc", "Models.cs"));
        var schema = File.ReadAllText(Path.Combine(root, "..", "ipc", "schema", "v1", "types.json"));

        var view = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "FileComparisonView.xaml.cs"));
        var document = File.ReadAllText(Path.Combine(root, "SimpleFile.Core", "ComparisonDocument.cs"));
        Assert.Contains("new FileComparisonView(comparison)", presenter);
        Assert.Contains("data.ComparisonType", document);
        Assert.Contains("data.BinaryRows.Select", document);
        Assert.Contains("_document.IsBinary", view);
        Assert.Contains("_rows = _document.Filter(", view);
        Assert.Contains("Lines.ItemsSource = _rows", view);
        Assert.Contains("BinaryDiffRow", models);
        Assert.Contains("\"binary_rows\"", schema);
    }

    [Fact]
    public void SidebarShellIcons_PassDirectoryIntentToShellIconImage()
    {
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var shellIcon = File.ReadAllText(Path.Combine(appRoot, "ShellIconLoader.cs"));
        var sidebar = File.ReadAllText(Path.Combine(appRoot, "SidebarView.xaml"));

        Assert.Contains("nameof(IsDirectory)", shellIcon);
        Assert.Contains("public bool IsDirectory", shellIcon);
        Assert.Contains("ShellIconLoader.ForPath(Path, IconSize, IsDirectory)", shellIcon);
        Assert.Contains("isDirectory || IsLikelyDirectoryPath(path)", shellIcon);
        Assert.Contains("ThumbnailCacheKey.CreatePathIconKey(path, treatAsDirectory, requestedSize)", shellIcon);
        Assert.NotEqual(SimpleFile.Core.ThumbnailCacheKey.CreatePathIconKey(@"C:\Example", true, 32),
            SimpleFile.Core.ThumbnailCacheKey.CreatePathIconKey(@"C:\Example", false, 32));
        Assert.Contains("ShouldRejectGenericIconIndex", shellIcon);
        Assert.Contains("info.iIcon == 0 && ShouldRejectGenericIconIndex(path, isDirectory)", shellIcon);

        var shellIconCount = CountOccurrences(sidebar, "<local:ShellIconImage");
        // The expanded tree uses a folder glyph. Shell extraction there can block on a disconnected share.
        var tree = sidebar[sidebar.IndexOf("x:Name=\"FolderTreeList\"", StringComparison.Ordinal)..];
        tree = tree[..tree.IndexOf("</ListView>", StringComparison.Ordinal)];
        Assert.DoesNotContain("<local:ShellIconImage", tree);
        Assert.Contains("Glyph=\"&#xE8B7;\"", tree);
        Assert.Equal(3, shellIconCount);
        Assert.Equal(shellIconCount, CountOccurrences(sidebar, "IsDirectory=\"True\""));
    }


    [Fact]
    public void TaskOptionsButton_IsBoundToCanChangeOptions()
    {
        var root = FindRepoRoot();
        var xaml = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "TransferProgressWindow.xaml"));
        var code = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "TransferProgressWindow.xaml.cs"));

        var button = Regex.Match(xaml, "<Button[^>]*Click=\"OnTaskOptionsClicked\"[^>]*/>", RegexOptions.Singleline);
        Assert.True(button.Success, "The per-task Options button is missing.");
        Assert.Contains("IsEnabled=\"{Binding CanChangeOptions}\"", button.Value);
        Assert.DoesNotContain("IsEnabled=\"{Binding CanCancel}\"", button.Value);

        // A plugin or archive-engine row has no per-task overrides, so the click does nothing for it.
        var handler = MethodBody(code, "void OnTaskOptionsClicked(");
        Assert.Contains("IsExternal", handler);
        Assert.True(
            handler.IndexOf("IsExternal", StringComparison.Ordinal) < handler.IndexOf("TransferOptionsDialog.ShowAsync(", StringComparison.Ordinal),
            "OnTaskOptionsClicked must return for an external row before it opens the dialog.");
    }

    [Fact]
    public void OnClosed_ClosesPluginWindowsBeforeTheSessionCleanup()
    {
        var root = FindRepoRoot();
        var mainWindow = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.xaml.cs"));
        var onClosed = MethodBody(mainWindow, "async void OnClosed(object sender, WindowEventArgs args)");

        var close = onClosed.IndexOf("ClosePluginWindows();", StringComparison.Ordinal);
        var cleanup = onClosed.IndexOf("await CleanupSessionAsync(", StringComparison.Ordinal);
        Assert.True(close >= 0, "OnClosed does not close the plugin windows.");
        Assert.True(cleanup >= 0, "OnClosed does not clean up the session.");
        Assert.True(close < cleanup, "Plugin windows must close before the session cleanup awaits.");

        var plugins = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginIntegrationController.cs"));
        Assert.Contains(".CloseAllNow()", MethodBody(plugins, "void ClosePluginWindows()"));
        // WindowsFor hands the manager a new host for every runtime, never a sealed one.
        Assert.Contains("new PluginWindowHost(", MethodBody(plugins, "IPluginWindowHost WindowsFor(string pluginId, CancellationTokenSource cts)"));
    }

    [Fact]
    public void PluginWindowHost_AttachAfterTheSeal_ClosesTheWindow()
    {
        var root = FindRepoRoot();
        var host = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginWindowHost.cs"));
        Assert.Contains("PluginWindowSet<Window>", host);
        Assert.Contains("\"A plugin window must be a Microsoft.UI.Xaml.Window.\"", host);

        // Attach: a refused window (the host is sealed) closes at once, before any chrome, and is not tracked.
        var attach = MethodBody(host, "public void Attach(object window, PluginWindowOptions options)");
        var track = attach.IndexOf(".TryTrack(", StringComparison.Ordinal);
        var chrome = attach.IndexOf("SecondaryWindowChrome.Apply(", StringComparison.Ordinal);
        Assert.True(track >= 0 && chrome > track, "Attach must ask TryTrack before it applies the chrome.");
        var refused = attach[track..chrome];
        Assert.Contains("Close", refused);
        Assert.Contains("return;", refused);

        // CloseAllAsync and CloseAllNow seal first, on the calling thread, before anything is enqueued or closed.
        var closeAll = MethodBody(host, "public Task CloseAllAsync()");
        var seal = closeAll.IndexOf(".Seal()", StringComparison.Ordinal);
        Assert.True(seal >= 0, "CloseAllAsync does not seal the host.");
        Assert.True(seal < closeAll.IndexOf("TryEnqueue(", StringComparison.Ordinal), "CloseAllAsync must seal before TryEnqueue.");
        Assert.True(closeAll.IndexOf("Close", seal, StringComparison.Ordinal) > seal);
        Assert.DoesNotContain("Close", closeAll[..seal]);

        var closeNow = MethodBody(host, "internal void CloseAllNow()");
        var sealNow = closeNow.IndexOf(".Seal()", StringComparison.Ordinal);
        Assert.True(sealNow >= 0, "CloseAllNow does not seal the host.");
        Assert.DoesNotContain("Close", closeNow[..sealNow]);
    }

    [Fact]
    public void PluginWindowHost_HidesOpenDialogsBeforeClosingAWindow()
    {
        // Carry-over (d): a dialog open on a plugin window holds the app-wide DialogHost gate. The host hides it before
        // it closes the window, so Disable, rescan, load failure and main-window close all release the gate.
        var root = FindRepoRoot();
        var host = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginWindowHost.cs"));

        var closeEach = MethodBody(host, "private void CloseEach(");
        var hide = closeEach.IndexOf("DialogHost.HideDialogsOn(", StringComparison.Ordinal);
        var close = closeEach.IndexOf("TryClose(", StringComparison.Ordinal);
        Assert.True(hide >= 0, "CloseEach does not hide the window's open dialogs.");
        Assert.True(close > hide, "CloseEach must hide the window's dialogs before it closes the window.");
        Assert.Contains("XamlRoot", closeEach[hide..close]);
        Assert.Contains("window.Content?.XamlRoot", host);
        Assert.Contains("window.Close()", MethodBody(host, "private static void TryClose(Window window)"));

        // CloseAllNow (the main window's OnClosed) goes through the same CloseEach.
        Assert.Contains("CloseEach(", MethodBody(host, "internal void CloseAllNow()"));
        Assert.Contains("CloseEach(", MethodBody(host, "public Task CloseAllAsync()"));
    }

    [Fact]
    public void PluginWindowHost_HidesOpenDialogsWhenAWindowClosesOnItsOwn()
    {
        // Carry-over (d), user-initiated close: a plugin window closed by its title-bar X, Alt+F4 or the plugin's own
        // Close() never goes through CloseEach, and WinUI does not complete a dialog's ShowAsync when its window
        // closes. Attach's Closed handler hides the window's dialogs too, so the app-wide gate is released either way.
        var root = FindRepoRoot();
        var host = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginWindowHost.cs"));

        var attach = MethodBody(host, "public void Attach(object window, PluginWindowOptions options)");
        var closed = attach.IndexOf("pluginWindow.Closed +=", StringComparison.Ordinal);
        Assert.True(closed >= 0, "Attach does not handle the plugin window's Closed event.");
        var handler = attach[closed..];
        var end = handler.IndexOf("};", StringComparison.Ordinal);
        Assert.True(end > 0, "Attach's Closed handler must be a block lambda that hides the window's dialogs.");
        handler = handler[..end];
        Assert.Contains("DialogHost.HideDialogsOn(XamlRootOf(pluginWindow))", handler);
        Assert.Contains("_windows.Remove(pluginWindow)", handler);
    }

    [Fact]
    public void PluginWindowHost_NormalizesOptionsAndChecksTheThreadBeforeTracking()
    {
        // Parked #72/#92: Attach refuses a call off the UI thread before anything is tracked, and the chrome only ever
        // sees options PluginWindowOptionsPolicy has checked (sizes clamped, a title present and cut to length).
        var root = FindRepoRoot();
        var host = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginWindowHost.cs"));
        var attach = MethodBody(host, "public void Attach(object window, PluginWindowOptions options)");

        var thread = attach.IndexOf("_queue.HasThreadAccess", StringComparison.Ordinal);
        var refusal = attach.IndexOf("throw new InvalidOperationException(\"Attach must be called on the UI thread.\");", StringComparison.Ordinal);
        var normalize = attach.IndexOf("PluginWindowOptionsPolicy.Normalize(options, ", StringComparison.Ordinal);
        var track = attach.IndexOf("_windows.TryTrack(", StringComparison.Ordinal);
        var chrome = attach.IndexOf("SecondaryWindowChrome.Apply(pluginWindow, normalized.Title, normalized.Width, normalized.Height);", StringComparison.Ordinal);
        Assert.True(thread >= 0, "Attach does not check the thread.");
        Assert.True(refusal > thread, "Attach must throw the UI-thread InvalidOperationException when off the UI thread.");
        Assert.True(normalize > refusal, "Attach must normalize the options after the thread check.");
        Assert.True(track > normalize, "Attach must check the thread and normalize the options before it tracks the window.");
        Assert.True(chrome > track, "Attach must apply the chrome from the normalized options.");
        Assert.DoesNotContain("options.Title", attach);
        Assert.DoesNotContain("options.Width", attach);
        Assert.DoesNotContain("options.Height", attach);

        // The DIP-to-pixel conversion saturates, so no size or DPI scale can overflow the physical size.
        var chromeSource = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "SecondaryWindowChrome.cs"));
        var resize = MethodBody(chromeSource, "public static void Resize(Window window, int logicalWidth, int logicalHeight)");
        Assert.Contains("PhysicalPixels(logicalWidth, scale)", resize);
        Assert.Contains("PhysicalPixels(logicalHeight, scale)", resize);
        Assert.Contains("Math.Clamp(Math.Round(logical * scale), 0, int.MaxValue)", chromeSource);
    }

    [Fact]
    public void DialogHost_ShowAsync_CompletesWhenTheHostHidesTheDialog()
    {
        // WinUI may never complete ShowAsync for a dialog whose window closed; the gate must not wait on it.
        var root = FindRepoRoot();
        var host = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "DialogHost.cs"));

        var show = MethodBody(host, "public static async Task<ContentDialogResult> ShowAsync(");
        Assert.Contains("Task.WhenAny(", show);
        Assert.Contains("Gate.Release()", show);
        Assert.Contains("Interlocked.Decrement(ref _openCount)", show);
        Assert.Contains("ContentDialogResult.None", show);

        var hide = MethodBody(host, "internal static int HideDialogsOn(XamlRoot? root)");
        Assert.Contains(".Hide()", hide);
        Assert.Contains("TrySetResult(", hide);
        AssertEveryHideIsGuarded(hide, "HideDialogsOn", ".Hide()", expected: 1);
    }

    [Fact]
    public void DialogHost_RunWithProgress_GuardsEveryHide()
    {
        var root = FindRepoRoot();
        var host = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "DialogHost.cs"));
        var body = MethodBody(host, "public static async Task<T> RunWithProgressAsync<T>(");

        AssertEveryHideIsGuarded(body, "RunWithProgressAsync", "dialog.Hide()", expected: 2);
        Assert.Equal(2, CountOccurrences(body, "dialog.XamlRoot is null"));
    }

    /// <summary>
    /// Every <paramref name="call"/> in <paramref name="body"/> sits inside a <c>try</c> block, and there are
    /// <paramref name="expected"/> of them.
    /// </summary>
    internal static void AssertEveryHideIsGuarded(string body, string method, string call, int expected)
    {
        var found = 0;
        for (var index = body.IndexOf(call, StringComparison.Ordinal); index >= 0; index = body.IndexOf(call, index + 1, StringComparison.Ordinal))
        {
            found++;
            Assert.True(IsInsideTry(body, index), $"{method}: the {call} at offset {index} is not inside a try block.");
        }

        Assert.Equal(expected, found);
    }

    /// <summary>True when <paramref name="index"/> lies inside the braces of some <c>try</c> block of <paramref name="body"/>.</summary>
    private static bool IsInsideTry(string body, int index)
    {
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(body[..index], @"\btry\s*\{"))
        {
            var depth = 0;
            for (var position = match.Index + match.Length - 1; position < index; position++)
            {
                if (body[position] == '{') depth++;
                else if (body[position] == '}') depth--;
            }

            if (depth > 0)
            {
                return true;
            }
        }

        return false;
    }

    [Fact]
    public void InitializePlugins_RendersOnceInsideTheBudgetedSpan_ThenSubscribesAndStartsBackends()
    {
        // Spec §5.2: the plugins-* startup span holds the manager, the hand-over of the prepared scan and one contribution
        // render. Changed is subscribed only after that render (the scan's own Changed would queue a second one into the
        // span), and startup backends start only after the mark and the subscription (no launch competes with the span,
        // and no Changed of theirs is missed).
        var root = FindRepoRoot();
        var plugins = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginIntegrationController.cs"));
        var body = MethodBody(plugins, "async Task InitializePluginsAsync(");

        int At(string text)
        {
            var index = body.IndexOf(text, StringComparison.Ordinal);
            Assert.True(index >= 0, $"InitializePluginsAsync has no '{text}'.");
            return index;
        }

        string[] ordered =
        [
            "timer.Lap(\"plugins-begin\")",
            "var manager = CreatePluginManager(fileOps, pending, cts);",
            "timer.Lap(\"plugins-manager-built\")",
            "await pending.Scan",
            "timer.Lap(\"plugins-scan-awaited\")",
            "DiscoverAsync(prepared, startBackends: false,",
            "timer.Lap(\"plugins-evaluated\")",
            "ApplyPluginContributions();",
            "timer.Mark(\"plugins-discovered\"",
            "manager.Changed += OnPluginsChanged;",
            "manager.StartStartupBackends();",
            "[info] Discovered: ",
        ];
        var positions = ordered.Select(At).ToList();
        for (var index = 1; index < ordered.Length; index++)
        {
            Assert.True(positions[index - 1] < positions[index], $"'{ordered[index - 1]}' must come before '{ordered[index]}'.");
        }

        var factory = MethodBody(plugins, "PluginManager CreatePluginManager(");
        Assert.Equal(1, CountOccurrences(factory, "new PluginManager("));
        Assert.DoesNotContain("DiscoverAsync(", factory);
        Assert.DoesNotContain("StartStartupBackends(", factory);
        Assert.Equal(1, CountOccurrences(body, "ApplyPluginContributions();"));
        Assert.Equal(1, CountOccurrences(plugins, "Changed += OnPluginsChanged"));
        Assert.Equal(1, CountOccurrences(plugins, "StartStartupBackends()"));
        // Sub-stages are laps: their file writes happen with the closing mark, outside the span they split.
        Assert.Equal(1, CountOccurrences(body, "timer.Mark("));
    }

    [Fact]
    public void ActivateVisiblePluginSections_OnlyQueuesBodyLoads()
    {
        // Carry-over #82: a body load runs plugin code, so it never runs inline inside a host layout pass.
        var root = FindRepoRoot();
        var sidebar = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginSidebarPresenter.cs"));
        var body = MethodBody(sidebar, "void ActivateVisiblePluginSections(");

        Assert.Contains("var key = PluginSidebarLayout.BodyLoadKey(view.Section);", body);
        Assert.Contains("_pluginBodyLoads.Request(key,", body);
        Assert.Equal(1, CountOccurrences(body, "LoadPluginSectionBodyAsync("));
        Assert.Equal(1, CountOccurrences(body, "() => LoadPluginSectionBodyAsync("));
    }

    [Fact]
    public void PluginWorkspaceView_NavigateAsync_AlwaysQueues()
    {
        // A plugin calling NavigateAsync from the UI thread must not re-enter a workspace sync inline.
        var root = FindRepoRoot();
        var view = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginWorkspaceView.cs"));
        var body = MethodBody(view, "public Task NavigateAsync(");

        Assert.Contains("PluginUiDispatch.EnqueueAsync(", body);
        Assert.DoesNotContain("RunAsync(", body);
    }

    [Fact]
    public void TogglePluginSection_ReplacesTheCollapsedListInsteadOfMutatingIt()
    {
        // A settings save on the thread pool reads the list; the toggle swaps in a new one instead of editing it.
        var root = FindRepoRoot();
        var sidebar = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginSidebarPresenter.cs"));
        var body = MethodBody(sidebar, "private void TogglePluginSection(");

        Assert.Contains("CollapsedPluginSidebarSections = [", body);
        Assert.DoesNotMatch(@"CollapsedPluginSidebarSections\s*\.\s*(Add|Remove)\(", body);
        Assert.DoesNotMatch(@"\b(collapsed|list)\s*\.\s*(Add|Remove)\(", body);
    }

    [Fact]
    public void ConnectAsync_WarmsPluginRenderingBeforeAwaitingTheService()
    {
        // Carry-over (h): the first contribution render's JIT runs while the file service starts. Normal priority,
        // queued before the first await, so it runs before the backend-started continuation (at Low it ran only after
        // ready; see the phase 4 Task 4 report).
        var root = FindRepoRoot();
        var window = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.xaml.cs"));
        var body = MethodBody(window, "private async Task ConnectAsync(");
        var prepare = body.IndexOf("PreparePluginScan()", StringComparison.Ordinal);
        var started = body.IndexOf("timer.Mark(\"backend-started\"", StringComparison.Ordinal);
        Assert.True(prepare >= 0 && started > prepare, "PreparePluginScan() must come before the backend-started mark.");

        var between = body[prepare..started];
        var enqueue = between.IndexOf("TryEnqueue(DispatcherQueuePriority.Normal,", StringComparison.Ordinal);
        Assert.True(enqueue >= 0, "No normal-priority TryEnqueue between PreparePluginScan() and backend-started.");
        var call = between.IndexOf(';', enqueue);
        Assert.Contains("WarmPluginRendering(", between[enqueue..call]);
        Assert.True(
            between.IndexOf("await ", StringComparison.Ordinal) < 0
            || between.IndexOf("await ", StringComparison.Ordinal) > enqueue,
            "The warm-up must be queued before the first await.");

        var plugins = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginIntegrationController.cs"));
        var warm = MethodBody(plugins, "void WarmPluginRendering(");
        Assert.DoesNotContain("PluginSectionsHost", warm);
        Assert.DoesNotContain("_plugins", warm);
        Assert.DoesNotContain("_pluginSectionViews", warm);
    }

    [Fact]
    public void ClassicNavigation_SeparatesBuiltInControlsFromAvailablePluginPins()
    {
        // Missing plugin offers stay in the saved layout. Only installed actions with a command reach Plugins → Pinned.
        var root = FindRepoRoot();
        var surface = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.CommandSurface.cs"));
        var body = MethodBody(surface, "private void ApplyCommandSurfaceLayout(");

        Assert.Contains("in ClassicNavigation.Controls", body);
        Assert.Contains("ToolbarActionCatalog.Find(id)", body);
        Assert.Contains("AddPrimaryToolbarElement(id, button);", body);
        Assert.DoesNotContain("layout.PrimaryToolbar", body);
        var catalog = File.ReadAllText(Path.Combine(root, "SimpleFile.Core", "ClassicMenuCatalog.cs"));
        Assert.Contains("new(\"Pinned\", PinnedActions(pins, commands, scope, canRun))", catalog);
        var pins = MethodBody(catalog, "private static IReadOnlyList<ClassicMenuItem> PinnedActions(");
        Assert.Contains("pins.Layout.PrimaryToolbar.Where(item => item.IsCommand)", pins);
        Assert.Contains("!actions.TryGetValue(item.Id, out var action)", pins);
        Assert.Contains("!commands.ContainsKey(item.Id)) continue;", pins);
    }

    [Fact]
    public void SettingsToolbarEditor_CarriesTheOfferedItems()
    {
        var root = FindRepoRoot();
        var settings = ReadSettingsWindowSource(Path.Combine(root, "SimpleFile.App"));

        Assert.Contains("OfferedPrimaryItems =", MethodBody(settings, "private CommandSurfaceLayout CurrentCommandSurfaceLayout("));
        // The copy is Core's, which carries the offers and the right-click menus (ContextMenuLayoutTests).
        Assert.Contains("CloneCommandSurfaceLayout(CommandSurfaceLayout layout) => layout.Clone();", settings);
        var core = File.ReadAllText(Path.Combine(root, "SimpleFile.Core", "CommandSurfaceLayout.cs"));
        Assert.Contains("OfferedPrimaryItems = [.. OfferedPrimaryItems ?? []],", core);

        // Save merges through the Core rule, against the layout the editor loaded, so an offer made while Settings was
        // open keeps its item (CommandSurfaceLayoutTests.MergeOffersFrom_*).
        Assert.Contains("_toolbarBaseline = CloneCommandSurfaceLayout(", MethodBody(settings, "private void ApplyCommandSurfaceLayout("));
        var applyTo = MethodBody(settings, "public void ApplyTo(UiSettings settings)");
        Assert.Contains(".MergeOffersFrom(current, _toolbarBaseline)", applyTo);
        Assert.DoesNotContain(".. current.OfferedPrimaryItems", applyTo);
    }

    [Fact]
    public void SyncPluginPanels_BuildsNoElement()
    {
        // Spec §5.2: the contribution render inside the plugins-* span only records the wanted panels. A panel's chrome
        // and body are built when it is shown, never by the sync.
        var root = FindRepoRoot();
        var panels = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginPanelHost.cs"));
        var body = MethodBody(panels, "void SyncPluginPanels(IReadOnlyList<PluginRecord> enabled)");

        Assert.DoesNotContain("new ", body);
        Assert.DoesNotContain("CreatePanelAsync", body);
        Assert.DoesNotContain("PluginPanelWindow", body);
        Assert.Contains("PluginPanelLayout.StillWanted(", body);

        var plugins = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginIntegrationController.cs"));
        Assert.Contains("SyncPluginPanels(enabled);", MethodBody(plugins, "void ApplyPluginContributions("));
        Assert.Contains("ClearPluginPanels();", MethodBody(plugins, "async Task DisposePluginsAsync("));
        Assert.Contains("PanelsFor = ", MethodBody(plugins, "PluginManager CreatePluginManager("));
    }

    [Fact]
    public void PluginPanelRegions_AreDeclaredInMainWindowXaml()
    {
        // Spec §7: the panel host is two regions of MainWindow.xaml, below and to the right of the panes.
        var root = FindRepoRoot();
        var xaml = System.Xml.Linq.XDocument.Load(Path.Combine(root, "SimpleFile.App", "MainWindow.xaml"));
        System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        System.Xml.Linq.XElement Named(string name) =>
            xaml.Descendants().SingleOrDefault(element => (string?)element.Attribute(x + "Name") == name)
            ?? throw new Xunit.Sdk.XunitException($"MainWindow.xaml has no element named {name}.");

        var shell = Named("FilePaneShell");
        var shellRows = shell.Elements().Single(element => element.Name.LocalName == "Grid.RowDefinitions").Elements().ToList();
        // Toolbar, panes and the bottom region; the core GitPanel row went with core Git in phase 4.
        Assert.Equal(3, shellRows.Count);
        Assert.Equal("Auto", (string?)shellRows[2].Attribute("Height"));

        var bottom = Named("PluginPanelBottomRegion");
        Assert.Same(shell, bottom.Parent);
        Assert.Equal("2", (string?)bottom.Attribute("Grid.Row"));
        Assert.Equal("Collapsed", (string?)bottom.Attribute("Visibility"));
        var bottomGrip = bottom.Descendants().Single(element => element.Name.LocalName == "RowResizeGrip");
        Assert.Equal("PluginPanel.BottomGrip", (string?)bottomGrip.Attribute("AutomationProperties.AutomationId"));

        var wrapper = Named("PanesAndPanelGrid");
        Assert.Same(shell, wrapper.Parent);
        var columns = wrapper.Elements().Single(element => element.Name.LocalName == "Grid.ColumnDefinitions").Elements()
            .Select(column => (string?)column.Attribute("Width")).ToList();
        Assert.Equal(["*", "0", "0"], columns);
        var panes = Named("FilePanes");
        Assert.Same(wrapper, panes.Parent);
        Assert.Same(panes, Named("PanesGrid").Parent);
        Assert.Same(panes, Named("ProviderSurface").Parent);
        Assert.Equal("Collapsed", (string?)Named("ProviderSurface").Attribute("Visibility"));
        Assert.Equal("0", (string?)Named("ProviderColumn").Attribute("Width"));
        Assert.Equal("0", (string?)Named("ProviderGripColumn").Attribute("Width"));
        Assert.Equal("PaneResizeGrip", Named("ProviderGrip").Name.LocalName);
        var rightGrip = Named("PluginPanelRightGrip");
        Assert.Equal("PaneResizeGrip", rightGrip.Name.LocalName);
        Assert.Equal("PluginPanel.RightGrip", (string?)rightGrip.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("1", (string?)rightGrip.Attribute("Grid.Column"));
        var right = Named("PluginPanelRightRegion");
        Assert.Same(wrapper, right.Parent);
        Assert.Equal("2", (string?)right.Attribute("Grid.Column"));
    }

    [Fact]
    public void PanelCommands_ShowFromCommandsAndToggleFromPinnedEntries()
    {
        // A panel's ordinary command shows it. Its pinned entry toggles it.
        // The plugin's ICommandHandler never receives a panel command.
        var root = FindRepoRoot();
        var plugins = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginIntegrationController.cs"));
        var run = MethodBody(plugins, "Task RunPluginCommandAsync(string hostCommandId)");
        var forCommand = run.IndexOf("PanelForCommand(", StringComparison.Ordinal);
        var show = run.IndexOf("ShowPluginPanelAsync(", StringComparison.Ordinal);
        var command = run.IndexOf("RunCommandAsync(", StringComparison.Ordinal);
        Assert.True(forCommand >= 0, "The command must check the panel host first.");
        Assert.True(show > forCommand, "RunPluginCommandAsync does not show the panel its command names.");
        Assert.True(command > show, "RunPluginCommandAsync must consult the panels before it runs the plugin's command.");
        Assert.Contains("return;", run[show..command]);

        var menu = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.ClassicMenu.cs"));
        Assert.Contains("InvokeClassicEntryAsync, DescribeClassicEntry", MethodBody(menu, "private void InstallClassicMenu("));
        var click = MethodBody(menu, "internal Task InvokeClassicEntryAsync(");
        var guard = click.IndexOf("!captured.CanDispatch(CaptureClassicMenu()?.Find(entry.Id, entry.IsPinned))", StringComparison.Ordinal);
        var toggle = click.IndexOf("if (entry.Action == ClassicMenuAction.TogglePanel)", StringComparison.Ordinal);
        Assert.True(guard >= 0 && toggle > guard, "Revalidate the captured pin before toggling its panel.");
        Assert.Contains("return;", click[guard..toggle]);
        Assert.Contains("await _panelHost.TogglePluginPanelAsync(entry.Id);", click[toggle..]);
        Assert.Contains("else await RunAppCommandAsync(entry.Id);", click[toggle..]);

        var panels = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginPanelHost.cs"));
        var handler = MethodBody(panels, "internal Task TogglePluginPanelAsync(");
        Assert.Contains("PanelForCommand(hostCommandId)", handler);
        Assert.Contains("if (IsPluginPanelShown(panel))", handler);
        Assert.Contains("HidePluginPanel();", handler);
        Assert.Contains("ShowPluginPanelAsync(panel.PluginId, panel.PanelId)", handler);
    }

    [Fact]
    public void PinnedPanelToggle_UsesCurrentStateForTextCheckAndAccessibleName()
    {
        // The same flyout item factory serves the full and compact menus on every opening.
        var root = FindRepoRoot();
        var menu = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.ClassicMenu.cs"));
        var describe = MethodBody(menu, "private string DescribeClassicEntry(");
        Assert.Contains("_panelHost.PanelForCommand(entry.Id)", describe);
        Assert.Contains("(entry.IsChecked ? \"Hide \" : \"Show \") + panel.Title", describe);
        var view = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "ClassicMenuView.cs"));
        var populate = MethodBody(view, "private void Populate(");
        // ClassicMenuGroupingTests checks that the pinned entries reach this submenu path.
        Assert.Contains("if (group.Submenu is { } title)", populate);
        Assert.Contains("sub.Items.Add(Create(snapshot.Capture(entry)))", populate);
        var create = MethodBody(view, "internal MenuFlyoutItem Create(");
        Assert.Contains("var description = _describe(entry);", create);
        Assert.Contains("new ToggleMenuFlyoutItem { IsChecked = entry.IsChecked }", create);
        Assert.Contains("item.Text = entry.Action == ClassicMenuAction.TogglePanel ? description : entry.Label;", create);
        Assert.Contains("Identify(item, (entry.IsPinned ? \"Pin.\" : \"Action.\") + entry.Id, description);", create);
        Assert.Contains("AutomationProperties.SetName(element, name);", MethodBody(view, "private static void Identify("));
        Assert.Contains("ToolTipService.SetToolTip(item, description);", create);
        Assert.Contains("item.Tag = invocation;", create);
        Assert.Contains("item.Click += OnItemClick;", create);
        Assert.Contains("OnItemClick(object sender, RoutedEventArgs args) => _ = _invoke((MenuFlyoutItem)sender);", view);

        // Hello offers a primary pin, so the UI smoke drives this path for real.
        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(
            Path.Combine(root, "SimpleFile.Tests", "Fixtures", "HelloPlugin", "plugin.json")));
        Assert.Contains(manifest.RootElement.GetProperty("contributions").GetProperty("toolbar").EnumerateArray(), entry =>
            entry.GetProperty("command").GetString() == "toggle-panel" && entry.GetProperty("placement").GetString() == "primary");
    }

    [Fact]
    public void PanelBodies_LoadOncePerPresentation()
    {
        // Spec §7: a panel's body is created once per presentation. The queue only drops a request while the key waits,
        // so a show during a running load must see the load marked on the chrome, and the load itself must not run or
        // place a second body for a presentation that already has one.
        var root = FindRepoRoot();
        var panels = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginPanelHost.cs"));
        var show = MethodBody(panels, "internal Task ShowPluginPanelAsync(string pluginId, string panelId)");
        var showGuard = show.IndexOf("PluginPanelLayout.NeedsBodyLoad(", StringComparison.Ordinal);
        Assert.True(showGuard >= 0, "ShowPluginPanelAsync does not ask PluginPanelLayout.NeedsBodyLoad.");
        Assert.True(showGuard < show.IndexOf("_pluginBodyLoads.Request(", StringComparison.Ordinal));
        Assert.Contains("chrome.LoadingPresentation", show[showGuard..]);

        var load = MethodBody(panels, "private async Task LoadPluginPanelBodyAsync(");
        var loadGuard = load.IndexOf("PluginPanelLayout.NeedsBodyLoad(", StringComparison.Ordinal);
        var mark = load.IndexOf("chrome.LoadingPresentation = presentation;", StringComparison.Ordinal);
        var create = load.IndexOf(".CreatePanelAsync(", StringComparison.Ordinal);
        Assert.True(loadGuard >= 0 && loadGuard < mark && mark < create,
            "LoadPluginPanelBodyAsync must check NeedsBodyLoad, then mark the load on the chrome, before CreatePanelAsync.");
        Assert.Contains("finally", load[create..]);
        Assert.Contains("chrome.LoadingPresentation = null;", load[create..]);
        var place = load.IndexOf("chrome.Body.Content = element;", StringComparison.Ordinal);
        Assert.Contains("chrome.Body.Content is not null", load[create..place]);

        var chrome = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginPanelWindow.cs"));
        Assert.Contains("public int? LoadingPresentation { get; set; }", chrome);
    }

    [Fact]
    public void PluginPanelWindow_IsTrackedByThePluginsWindowHost()
    {
        // Teardown (Disable, rescan, load failure) and the main window's OnClosed close a detached panel's window first,
        // through the same window set and seal as plugin windows.
        var root = FindRepoRoot();
        var panels = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginPanelHost.cs"));
        Assert.Contains("PluginWindowHostFor(", panels);
        Assert.Contains(".TrackHostWindow(", MethodBody(panels, "private Task DetachPluginPanelAsync("));

        var host = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginWindowHost.cs"));
        var track = MethodBody(host, "internal void TrackHostWindow(Window window)");
        Assert.Contains("_windows.TryTrack(window)", track);
        Assert.Contains("TryClose(window)", track);
        Assert.Contains("DialogHost.HideDialogsOn(XamlRootOf(window))", track);
        Assert.Contains("_windows.Remove(window)", track);
        Assert.DoesNotContain("SecondaryWindowChrome", track);

        var window = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginPanelWindow.cs"));
        Assert.Contains("sealed class PluginPanelWindow : Window", window);
        Assert.Contains("SecondaryWindowChrome.Apply(this, ", window);
        Assert.Contains("PluginPanelLayout.WindowWidth, PluginPanelLayout.WindowHeight", window);
    }

    [Fact]
    public void PanelBodies_LoadThroughTheQueueWithThePanelSlotKey()
    {
        // Carry-over #82: a panel's first activation never nests inside a host pass, so its body load is queued.
        var root = FindRepoRoot();
        var panels = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginPanelHost.cs"));
        var show = MethodBody(panels, "internal Task ShowPluginPanelAsync(string pluginId, string panelId)");

        Assert.Contains("var key = PluginPanelLayout.BodyLoadKey(panel);", show);
        Assert.Contains("_pluginBodyLoads.Request(key,", show);
        Assert.DoesNotContain("CreatePanelAsync(", show);
        Assert.Equal(1, CountOccurrences(show, "LoadPluginPanelBodyAsync("));
        Assert.Equal(1, CountOccurrences(show, "() => LoadPluginPanelBodyAsync("));

        foreach (var signature in new[] { "private Task DetachPluginPanelAsync(", "private Task DockPluginPanelAsync(" })
        {
            var body = MethodBody(panels, signature);
            Assert.Contains("_pluginBodyLoads.Request(PluginPanelLayout.BodyLoadKey(", body);
            Assert.DoesNotContain("CreatePanelAsync(", body);
        }

        // The one place the body is created; a failure shows in the body.
        var load = MethodBody(panels, "private async Task LoadPluginPanelBodyAsync(");
        Assert.Contains(".CreatePanelAsync(", load);
        Assert.Contains("This panel could not be loaded: ", load);
        Assert.Equal(1, CountOccurrences(panels, ".CreatePanelAsync("));
    }

    [Fact]
    public void PluginPanelsService_QueuesShowAndHide()
    {
        // IPluginPanels is callable from any thread and never runs inline on the UI thread.
        var root = FindRepoRoot();
        var panels = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginPanelHost.cs"));
        Assert.Contains("class PluginPanelsService", panels);
        Assert.Contains(": IPluginPanels", panels);

        var show = MethodBody(panels, "public Task ShowAsync(string panelId, CancellationToken ct)");
        Assert.Contains("PluginUiDispatch.EnqueueAsync", show);
        Assert.DoesNotContain("RunAsync(", show);

        var hide = MethodBody(panels, "public void Hide(string panelId)");
        Assert.Contains("TryEnqueue(", hide);
    }

    [Fact]
    public void BuildContextMenuRequest_FillsFolderFlagsAndSelectionDecorationPlugins()
    {
        // Menus read the decorations the active pane already has; building a menu never asks a provider.
        var root = FindRepoRoot();
        var commands = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.Commands.cs"));
        var body = MethodBody(commands, "private ContextMenuRequest BuildContextMenuRequest(");

        Assert.Matches(@"FolderFlags\s*=\s*decorations\.FolderFlags", body);
        Assert.Matches(@"SelectionDecorationPlugins\s*=\s*decorations\.PluginsFor\(", body);
        Assert.Contains(".Decorations", body);
        Assert.DoesNotContain("GetRowDecorationsAsync(", body);
        Assert.DoesNotContain(".DecorateAsync(", body);
        Assert.DoesNotContain("InvalidateDecorationsAsync(", body);
    }

    [Fact]
    public void FileRowView_RendersDecorationsThroughTheBrushAllowList()
    {
        // A plugin's brush key is a hint: it is drawn only through the allow-list, against the row's own theme.
        var root = FindRepoRoot();
        var view = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "FileRowView.xaml.cs"));
        Assert.Contains("ThemeResourceLookup.Brush(this, DecorationBrushKeys.Normalize(", view);
        Assert.Contains("Row.DecorationText", view);
        Assert.Contains("DecorationTooltip", view);
        Assert.DoesNotContain("GitText", view);
        Assert.DoesNotContain("GitStatusBrushKey", view);

        var rows = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "ExplorerRows.cs"));
        Assert.Contains("\"git\" => DecorationText", rows);
        foreach (var member in new[] { "DecorationText", "DecorationBrushKey", "DecorationTooltip", "DecorationPlugins" })
        {
            Assert.Matches($@"public [\w<>?]+ {member} \{{ get; set; \}}", rows);
        }

        var chrome = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.Chrome.cs"));
        var toRow = MethodBody(chrome, "private FileRow ToFileRow(FileEntry entry, PaneId pane)");
        Assert.Contains(".Decorations", toRow);
        var same = chrome[chrome.IndexOf("private static bool SameFileRow(", StringComparison.Ordinal)..];
        same = same[..same.IndexOf(';')];
        foreach (var member in new[] { "DecorationText", "DecorationBrushKey", "DecorationTooltip", "DecorationPlugins" })
        {
            Assert.Contains("left." + member, same);
        }

        // A row whose free columns or lazy cells changed (a "…" that filled in) is a changed row, or the list keeps the old one.
        foreach (var member in new[] { "CreatedText", "AccessedText", "AttributesText" })
        {
            Assert.Contains("left." + member + " == right." + member, same);
        }

        Assert.Contains("left.SameLazyCells(right)", same);
        Assert.Contains("public bool SameLazyCells(FileRow other)", rows);

        // The status column shows only when a decoration provider exists, not with the legacy Git switch.
        var layout = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "WindowLayoutController.cs"));
        var effective = MethodBody(layout, "private ColumnLayout EffectiveColumnsForPane(");
        Assert.Contains("RowDecorations.HasProviders", effective);
        Assert.DoesNotContain("IsGitIntegrationEnabled", effective);
    }

    [Theory]
    [InlineData("Default")]
    [InlineData("Light")]
    [InlineData("Dark")]
    [InlineData("HighContrast")]
    public void TextAndActionLabelsStayLegibleOnInteractiveRows(string theme)
    {
        var app = System.Xml.Linq.XDocument.Load(Path.Combine(FindRepoRoot(), "SimpleFile.App", "App.xaml"));
        System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var resources = app.Descendants().Single(node => node.Name.LocalName == "ResourceDictionary" &&
            node.Attribute(x + "Key")?.Value == theme);
        uint Color(string brush)
        {
            var hex = resources.Elements().Single(item => item.Attribute(x + "Key")?.Value == brush)
                .Attribute("Color")!.Value.TrimStart('#');
            return Convert.ToUInt32(hex.Length == 6 ? "FF" + hex : hex, 16);
        }

        static double Light(uint foreground, uint background)
        {
            var alpha = (foreground >> 24) / 255d;
            double Channel(int shift)
            {
                var value = (((foreground >> shift) & 255) * alpha + ((background >> shift) & 255) * (1 - alpha)) / 255;
                return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Channel(16) + 0.7152 * Channel(8) + 0.0722 * Channel(0);
        }

        foreach (var surface in new[] { "Tertiary", "Hover", "Pressed", "Selected" })
        {
            var background = Color($"SfBg{surface}Brush");
            var b = Light(background, background) + 0.05;
            foreach (var text in new[] { "TextPrimary", "TextMuted", "Accent", "DecorationAdded", "DecorationDeleted",
                "DecorationModified", "DecorationUntracked" })
            {
                var f = Light(Color($"Sf{text}Brush"), background) + 0.05;
                var ratio = Math.Max(f, b) / Math.Min(f, b);
                Assert.True(ratio >= 4.5, $"{theme} {text} on {surface} measured {ratio:F2} to 1.");
            }
        }
    }

    [Fact]
    public void ThemeDictionaries_DefineTheDecorationBrushes()
    {
        // The decoration keys must remain stable for plugins. The 2.0 colours also
        // cover small action labels on selected, hovered and pressed rows.
        var root = FindRepoRoot();
        var app = System.Xml.Linq.XDocument.Load(Path.Combine(root, "SimpleFile.App", "App.xaml"));
        System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var themes = app.Descendants()
            .Where(element => element.Name.LocalName == "ResourceDictionary" && element.Attribute(x + "Key") is not null)
            .ToList();
        Assert.Equal(["Default", "Dark", "Light", "HighContrast"], themes.Select(theme => theme.Attribute(x + "Key")!.Value));
        var expected = new Dictionary<string, string[]>
        {
            ["Default"] = ["#4EC9B0", "#E5C07B", "#79C0FF", "#FF958D"],
            ["Dark"] = ["#4EC9B0", "#E5C07B", "#79C0FF", "#FF958D"],
            ["Light"] = ["#116C31", "#805400", "#075CB8", "#B51B29"],
            ["HighContrast"] = ["#FFFF00", "#FFFF00", "#FFFFFF", "#FFFF00"],
        };
        foreach (var theme in themes)
        {
            string? Color(string key) => theme.Elements()
                .FirstOrDefault(element => element.Attribute(x + "Key")?.Value == key)?.Attribute("Color")?.Value;

            var states = new[] { "Added", "Modified", "Untracked", "Deleted" };
            var colours = expected[theme.Attribute(x + "Key")!.Value];
            for (var i = 0; i < states.Length; i++)
            {
                Assert.Equal(colours[i], Color($"SfDecoration{states[i]}Brush"));
            }

            Assert.DoesNotContain(theme.Elements(), element => element.Attribute(x + "Key")?.Value.StartsWith("SfGit", StringComparison.Ordinal) == true);
        }

        var builder = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginSettingsPanelBuilder.cs"));
        Assert.Contains("Brush(\"SfDecorationDeletedBrush\")", builder);
        Assert.DoesNotContain("SfGitDeletedBrush", builder);
    }

    [Fact]
    public void StartupReady_RedecoratesAfterMarkingReady()
    {
        // Carry-over (h): no decoration request precedes ready, and the folder shown at startup is still decorated.
        var root = FindRepoRoot();
        var appRoot = Path.Combine(root, "SimpleFile.App");
        var callers = Directory.EnumerateFiles(appRoot, "*.cs")
            .Where(path => File.ReadAllText(path).Contains("MarkStartupReady(", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .ToList();
        Assert.Equal(["PluginSidebarPresenter.cs"], callers);

        var sidebar = File.ReadAllText(Path.Combine(appRoot, "PluginSidebarPresenter.cs"));
        Assert.Equal(1, CountOccurrences(sidebar, "MarkStartupReady("));
        var body = MethodBody(sidebar, "void QueuePluginSectionActivation(");
        var queued = body.IndexOf("TryEnqueue(DispatcherQueuePriority.Low", StringComparison.Ordinal);
        var mark = body.IndexOf(".RowDecorations.MarkStartupReady();", StringComparison.Ordinal);
        var redecorate = body.IndexOf("ObserveAsync(", mark < 0 ? 0 : mark, StringComparison.Ordinal);
        Assert.True(queued >= 0, "QueuePluginSectionActivation does not queue its callback at Low priority.");
        Assert.True(mark > queued, "MarkStartupReady is not called inside the Low-priority callback.");
        Assert.True(redecorate > mark, "No ObserveAsync follows MarkStartupReady.");
        Assert.Contains(".InvalidateDecorationsAsync()", body[redecorate..]);
    }

    [Fact]
    public void ApplyRowDecorationSource_OnlyQueues()
    {
        // Carry-over #82: setting the source runs inside ApplyPluginContributions, so it only queues thread-pool work.
        var root = FindRepoRoot();
        var plugins = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginIntegrationController.cs"));
        var body = MethodBody(plugins, "void ApplyRowDecorationSource(");

        Assert.Contains("SetSource(", body);
        Assert.Contains("new PluginRowDecorationSource(", body);
        Assert.Contains("PluginContributionAdapter.RowDecorationProviders(", body);
        Assert.Contains("ObserveAsync(", body);
        Assert.DoesNotContain("await", body);
        Assert.DoesNotContain("GetRowDecorationsAsync(", body);
        Assert.DoesNotContain(".DecorateAsync(", body);

        Assert.Contains("ApplyRowDecorationSource();", MethodBody(plugins, "void ApplyPluginContributions("));
        Assert.Contains("ApplyRowDecorationSource();", MethodBody(plugins, "void OnPluginWorkspaceInitialized("));
        Assert.Contains("RowDecorations.SetSource(null)", MethodBody(plugins, "async Task DisposePluginsAsync("));
        var options = MethodBody(plugins, "PluginManager CreatePluginManager(");
        Assert.Matches(@"InvalidateDecorations\s*=\s*\w+\s*=>\s*_\s*=\s*ObserveAsync\(", options);
    }

    [Fact]
    public void PluginSettingsCard_WritesThroughWriteSettingAsync()
    {
        // Review Focus 1: a declarative setting written from Settings > Plugins re-decorates at once.
        var root = FindRepoRoot();
        var settings = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "SettingsWindow.Plugins.cs"));
        var build = settings.IndexOf("builder.Build(", StringComparison.Ordinal);
        Assert.True(build >= 0, "SettingsWindow.Plugins.cs does not call builder.Build(.");
        var call = settings[build..settings.IndexOf(");", build, StringComparison.Ordinal)];
        Assert.Contains("WriteSettingAsync(record.Id,", call);
        Assert.DoesNotContain("SetSettingAsync(", call);

        var builder = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginSettingsPanelBuilder.cs"));
        Assert.Contains("public static string SettingAutomationId(string pluginId, string key) => $\"PluginSetting.{pluginId}.{key}\";", builder);
        var control = MethodBody(builder, "private FrameworkElement SettingControl(");
        Assert.Contains("SetAutomationId(", control);
        Assert.Contains("SettingAutomationId(pluginId, spec.Key)", control);
    }

    [Fact]
    public void InitializePlugins_StartsTheLegacyMigrationAfterTheMark()
    {
        // The migration writes settings; it stays out of the budgeted span and starts once the backends may start.
        var root = FindRepoRoot();
        var plugins = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginIntegrationController.cs"));
        var body = MethodBody(plugins, "async Task InitializePluginsAsync(");
        const string migration = "_ = ObserveAsync(manager.MigrateLegacySettingsAsync(cts.Token));";

        Assert.Equal(1, CountOccurrences(plugins, "MigrateLegacySettingsAsync("));
        var mark = body.IndexOf("timer.Mark(\"plugins-discovered\"", StringComparison.Ordinal);
        var backends = body.IndexOf("manager.StartStartupBackends();", StringComparison.Ordinal);
        var migrate = body.IndexOf(migration, StringComparison.Ordinal);
        Assert.True(mark >= 0 && backends > mark, "StartStartupBackends must follow the plugins-discovered mark.");
        Assert.True(migrate > backends, "The legacy settings migration must start right after StartStartupBackends.");
    }

    [Fact]
    public void PinnedActions_KeepShownPanelsVisibleWhenTheSelectionStopsMatching()
    {
        // Reuse the active pane's selection and decorations on each capture, even if the overflow set hasn't changed.
        var root = FindRepoRoot();
        var menu = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.ClassicMenu.cs"));
        var capture = MethodBody(menu, "private ClassicMenuSnapshot? CaptureClassicMenu(");
        Assert.Contains("SelectedRowsForPane(pane)", capture);
        Assert.Contains("BuildContextMenuRequest(rows, classicMenu: true)", capture);
        Assert.Contains("new ClassicMenuPins(workspace.Settings.CommandSurface, ToolbarActionCatalog.All, _panelHost.Panels,", capture);
        Assert.Contains("_panelHost.IsPluginPanelShownForCommand", capture);
        Assert.Contains("ClassicMenuLayout.Project(PaletteCatalog(), scope, CanRun, pins, workspace.Settings.ShortcutOverrides)", capture);
        var layout = File.ReadAllText(Path.Combine(root, "SimpleFile.Core", "ClassicMenuLayout.cs"));
        Assert.Contains("ClassicMenuCatalog.Build(commands, scope, canRun, pins, shortcuts)", MethodBody(layout, "static ClassicMenuLayout Project("));
        var catalog = File.ReadAllText(Path.Combine(root, "SimpleFile.Core", "ClassicMenuCatalog.cs"));
        var pins = MethodBody(catalog, "private static IReadOnlyList<ClassicMenuItem> PinnedActions(");
        Assert.Contains("var shown = toggle && pins.IsPanelShown(item.Id);", pins);
        Assert.Contains("if (!shown && !PluginMenuWhen.Evaluate(action.When, action.PluginId!, scope)) continue;", pins);
        Assert.Contains("toggle ? ClassicMenuAction.TogglePanel : ClassicMenuAction.Dispatch", pins);
        Assert.Contains("canRun(item.Id, route), route, shown,", pins);

        var window = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.xaml.cs"));
        var sync = MethodBody(window, "private void SyncFromWorkspaceCore()");
        var apply = sync.IndexOf("ApplyCommandSurfaceLayout();", StringComparison.Ordinal);
        Assert.True(
            apply >= 0 && apply < sync.IndexOf("ApplyPrimaryOverflowVisibility(_primaryToolbarOverflow);", StringComparison.Ordinal),
            "SyncFromWorkspaceCore does not apply the toolbar visibility after the command surface.");
    }

    [Fact]
    public void PublishShownPluginPanel_RefreshesNavigationAndEachFlyoutReadsFreshState()
    {
        // The navigation strip refreshes when state is published. Pins are rebuilt when the flyout opens.
        var root = FindRepoRoot();
        var panels = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginPanelHost.cs"));
        var body = MethodBody(panels, "private void PublishShownPluginPanel(");

        var key = body.IndexOf("_shownPluginPanelStateKey =", StringComparison.Ordinal);
        var apply = body.IndexOf("RefreshToolbarVisibility()", StringComparison.Ordinal);
        var controls = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.Controls.cs"));
        Assert.Contains("() => ApplyPrimaryOverflowVisibility(_primaryToolbarOverflow)", controls);
        Assert.True(key >= 0 && apply > key, "PublishShownPluginPanel must recompute the toolbar visibility after it publishes the state.");

        var window = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.xaml.cs"));
        Assert.Contains("ApplyPrimaryToolbarCommandVisibility(overflowed);", MethodBody(window, "private void ApplyPrimaryOverflowVisibility("));
        Assert.Contains("InstallClassicMenu();", window);
        var menu = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.ClassicMenu.cs"));
        Assert.Contains("CaptureClassicMenu,", MethodBody(menu, "private void InstallClassicMenu("));
        var view = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "ClassicMenuView.cs"));
        var heading = MethodBody(view, "private Button Heading(");
        var opening = heading.IndexOf("flyout.Opening +=", StringComparison.Ordinal);
        var clear = heading.IndexOf("ReleaseItems(flyout.Items);", StringComparison.Ordinal);
        var capture = heading.IndexOf("_capture() is not { } snapshot", StringComparison.Ordinal);
        Assert.True(opening >= 0 && clear > opening && capture > clear, "Every opening must replace the previous snapshot.");
        Assert.Contains("Populate(flyout.Items, menu, snapshot)", heading[capture..]);
        Assert.Contains("Populate(sub.Items, menu, snapshot)", heading[capture..]);
        var closed = heading.IndexOf("flyout.Closed +=", StringComparison.Ordinal);
        Assert.True(closed > capture, "Closing must retire the snapshot even if the flyout is never reopened.");
        Assert.Contains("ReleaseItems(flyout.Items);", heading[closed..]);
        var populate = MethodBody(view, "private void Populate(");
        Assert.Contains("sub.PreviewKeyDown += OnArrow;", populate);
        Assert.Contains("item.PreviewKeyDown += OnArrow;", populate);
        var release = MethodBody(view, "private void ReleaseItems(");
        var detach = release.IndexOf("entry.PreviewKeyDown -= OnArrow;", StringComparison.Ordinal);
        Assert.True(detach >= 0 && detach < release.IndexOf("if (entry is", StringComparison.Ordinal),
            "Detach keyboard navigation from both commands and submenus before releasing their snapshots.");
        Assert.Contains("ReleaseItems(sub.Items);", release);
        Assert.Contains("item.Click -= OnItemClick;", release);
        Assert.Contains("item.Tag = null;", release);
        Assert.Contains("items.Clear();", release);
    }

    [Fact]
    public void SettingsSave_ReappliesThePluginToolbarPlacementsBeforeItSaves()
    {
        // Spec §7: after a toolbar Reset the enabled plugins offer their items again. Settings hands MainWindow its
        // layout through the apply callback, which re-applies the placements (without a save of its own) before the
        // toolbar is rebuilt; the Settings save that follows writes them.
        var root = FindRepoRoot();
        var window = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.xaml.cs"));
        var construct = window[window.IndexOf("new SettingsWindowHost(", StringComparison.Ordinal)..];
        construct = construct[..construct.IndexOf(");", StringComparison.Ordinal)];
        Assert.Contains("ApplySettingsCommandSurfaceLayout,", construct);
        Assert.DoesNotContain("            ApplyCommandSurfaceLayout,", construct);

        var plugins = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginIntegrationController.cs"));
        var apply = MethodBody(plugins, "void ApplySettingsCommandSurfaceLayout(");
        var placements = apply.IndexOf("ApplyPluginToolbarPlacements(", StringComparison.Ordinal);
        Assert.True(placements >= 0, "The Settings apply must re-apply the plugin toolbar placements.");
        Assert.Contains("save: false", apply);
        Assert.True(apply.IndexOf("ApplyCommandSurfaceLayout();", StringComparison.Ordinal) > placements);
        Assert.Contains("if (added && save)", MethodBody(plugins, "private bool ApplyPluginToolbarPlacements("));

        var host = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "SettingsWindowHost.cs"));
        // The smoke tests exercise the editor lifetime and saving across a reconnect.
        // Keep this wiring check specific to reapplying the plugin toolbar before persistence.
        Assert.Contains("applyCommandSurfaceLayout();", MethodBody(host, "private void ApplyChangedSettings("));
        var save = host.IndexOf("settingsWindow.ApplyTo(current.Settings);", StringComparison.Ordinal);
        Assert.True(save >= 0);
        var applied = host.IndexOf("ApplyChangedSettings(current, listedWith);", save, StringComparison.Ordinal);
        Assert.True(applied > save && host.IndexOf("await current.SaveUiSettingsAsync(", save, StringComparison.Ordinal) > applied);
    }

    [Fact]
    public void PluginPanelGrips_EndTheDragWhenTheyLoseThePointer()
    {
        // As the column thumbs do (MainWindow.Columns.cs): Alt+Tab or a touch cancel ends the capture without a
        // release, and the drag must not stay on.
        var root = FindRepoRoot();
        var xaml = System.Xml.Linq.XDocument.Load(Path.Combine(root, "SimpleFile.App", "MainWindow.xaml"));
        System.Xml.Linq.XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        foreach (var name in new[] { "PluginPanelRightGrip", "PluginPanelBottomGrip" })
        {
            var grip = xaml.Descendants().Single(element => (string?)element.Attribute(x + "Name") == name);
            Assert.Equal("OnPluginPanelGripReleased", (string?)grip.Attribute("PointerReleased"));
            Assert.Equal("OnPluginPanelGripReleased", (string?)grip.Attribute("PointerCanceled"));
            Assert.Equal("OnPluginPanelGripReleased", (string?)grip.Attribute("PointerCaptureLost"));
        }

        var panels = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "PluginPanelHost.cs"));
        Assert.Contains("_pluginPanelGripDragging = false;", MethodBody(panels, "internal async Task OnPluginPanelGripReleasedAsync("));
        var columns = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.Columns.cs"));
        Assert.Contains("thumb.PointerCaptureLost += OnColumnThumbReleased;", columns);
    }

    /// <summary>The body of the first method whose declaration contains <paramref name="signature"/>, braces included.</summary>
    private static string MethodBody(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"'{signature}' was not found.");
        var open = source.IndexOf('{', start);
        var depth = 0;
        for (var index = open; index < source.Length; index++)
        {
            if (source[index] == '{') depth++;
            else if (source[index] == '}' && --depth == 0) return source[open..(index + 1)];
        }

        throw new InvalidOperationException($"'{signature}' has no closing brace.");
    }

    private static string ReadExplorerWorkspaceSource(string coreRoot)
    {
        return string.Join(
            Environment.NewLine,
            Directory.EnumerateFiles(coreRoot, "ExplorerWorkspace*.cs")
                .OrderBy(Path.GetFileName)
                .Select(File.ReadAllText));
    }

    [Fact]
    public void PluginLocations_NeverResolveFromLocalAppData()
    {
        // User requirement 2026-11-09: every plugin file stays in the installation folder, and nothing falls back to
        // %LOCALAPPDATA%\SumaFile.
        var root = FindRepoRoot();
        string[] sources =
        [
            Path.Combine(root, "SimpleFile.PluginHost", "Discovery", "PluginDiscovery.cs"),
            Path.Combine(root, "SimpleFile.PluginHost", "Trust", "PluginApprovalStore.cs"),
            Path.Combine(root, "SimpleFile.App", "PluginIntegrationController.cs"),
            Path.Combine(root, "SimpleFile.App", "SettingsWindow.Plugins.cs"),
        ];

        foreach (var source in sources)
        {
            var text = File.ReadAllText(source);
            Assert.False(text.Contains("LocalApplicationData", StringComparison.Ordinal), $"{source} resolves LocalApplicationData");
            Assert.False(text.Contains("UserRoot", StringComparison.Ordinal), $"{source} still names UserRoot");
        }
    }

    [Fact]
    [Trait("Category", "PluginSource")]
    public void PluginUiSources_NeverResolveTempOrUserFolders()
    {
        // Plugin UI code runs in SumaFile's process: a temp or user folder it resolved itself would be outside the
        // installation folder. Backends get TMP and TEMP inside their data folder instead.
        var pluginsFolder = Path.Combine(PluginTestInputs.SourceRoot, "plugins");
        var sources = Directory.GetDirectories(pluginsFolder)
            .Select(plugin => Path.Combine(plugin, "ui"))
            .Where(Directory.Exists)
            .SelectMany(ui => Directory.EnumerateFiles(ui, "*.cs", SearchOption.AllDirectories))
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(segment =>
                segment.Equals("bin", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("obj", StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.NotEmpty(sources);
        foreach (var source in sources)
        {
            var text = File.ReadAllText(source);
            foreach (var forbidden in new[] { "GetTempPath", "GetTempFileName", "SpecialFolder." })
            {
                Assert.False(text.Contains(forbidden, StringComparison.Ordinal), $"{source} uses {forbidden}");
            }
        }
    }

    /// <summary>
    /// Every plugin copy target replaces only the plugin folders it copies, so a file a rebuild dropped does not
    /// linger. The Debug output's <c>plugins</c> folder also holds user-installed plugins and, beside it, the
    /// app-owned files, so neither it nor anything else is ever removed whole.
    /// </summary>
    [Fact]
    public void PluginCopyTargets_ReplaceOnlyTheirOwnFolders()
    {
        var root = FindRepoRoot();
        var app = System.Xml.Linq.XDocument.Load(Path.Combine(root, "SimpleFile.App", "SimpleFile.App.csproj"));
        var tests = System.Xml.Linq.XDocument.Load(Path.Combine(root, "SimpleFile.Tests", "SimpleFile.Tests.csproj"));

        var bundled = CopyTargetSteps(app, "CopyBundledPlugins");
        var bundledRemove = Assert.Single(bundled, step => step.Name == "RemoveDir");
        Assert.Matches(@"^@\(\w+->'\$\(OutDir\)plugins\\%\(Filename\)%\(Extension\)'\)$", bundledRemove.Directories);
        var folders = Assert.Single(
            CopyTargetElements(app, "CopyBundledPlugins"),
            element => element.Name.LocalName == bundledRemove.Directories[2..bundledRemove.Directories.IndexOf("->", StringComparison.Ordinal)]);
        Assert.Equal(
            "$([System.IO.Directory]::GetDirectories('$(BundledPluginsStagingDir)'))",
            (string?)folders.Attribute("Include"));
        AssertRemovesBeforeEveryCopy(bundled, "CopyBundledPlugins");

        var remote = CopyTargetSteps(tests, "CopyRemotePluginFixture");
        var remoteRemove = Assert.Single(remote, step => step.Name == "RemoveDir");
        Assert.Equal(@"$(RemoteFixtureDest)plugins\com.sumafile.remote", remoteRemove.Directories);
        Assert.Null(remoteRemove.Condition);
        AssertRemovesBeforeEveryCopy(remote, "CopyRemotePluginFixture");

        var git = CopyTargetSteps(tests, "CopyGitPluginFixture");
        var gitRemove = Assert.Single(git, step => step.Name == "RemoveDir");
        Assert.Equal(@"$(GitFixtureDest)plugins\com.sumafile.git", gitRemove.Directories);
        Assert.Null(gitRemove.Condition);
        AssertRemovesBeforeEveryCopy(git, "CopyGitPluginFixture");

        foreach (var step in bundled.Concat(remote).Concat(git).Where(step => step.Name == "RemoveDir"))
        {
            foreach (var whole in new[]
            {
                "$(OutDir)plugins", @"$(OutDir)plugins\", "$(OutDir)",
                "$(RemoteFixtureDest)", @"$(RemoteFixtureDest)plugins", @"$(RemoteFixtureDest)plugins\",
                "$(GitFixtureDest)", @"$(GitFixtureDest)plugins", @"$(GitFixtureDest)plugins\",
            })
            {
                Assert.NotEqual(whole, step.Directories);
            }
        }
    }

    private static List<System.Xml.Linq.XElement> CopyTargetElements(System.Xml.Linq.XDocument project, string target) =>
        project.Descendants()
            .Single(element => element.Name.LocalName == "Target" && (string?)element.Attribute("Name") == target)
            .Descendants()
            .ToList();

    private static List<(string Name, string Directories, string? Condition)> CopyTargetSteps(
        System.Xml.Linq.XDocument project, string target) =>
        project.Descendants()
            .Single(element => element.Name.LocalName == "Target" && (string?)element.Attribute("Name") == target)
            .Elements()
            .Where(element => element.Name.LocalName is "RemoveDir" or "Copy")
            .Select(element => (element.Name.LocalName, (string?)element.Attribute("Directories") ?? "", (string?)element.Attribute("Condition")))
            .ToList();

    private static void AssertRemovesBeforeEveryCopy(List<(string Name, string Directories, string? Condition)> steps, string target)
    {
        var firstCopy = steps.FindIndex(step => step.Name == "Copy");
        var remove = steps.FindIndex(step => step.Name == "RemoveDir");
        Assert.True(firstCopy >= 0, $"{target} copies nothing.");
        Assert.True(remove >= 0 && remove < firstCopy, $"{target} must remove its folder before its first Copy.");
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "SimpleFile.App", "MainWindow.xaml.cs");
            if (File.Exists(candidate))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate src-winui source root.");
    }

    [Fact]
    public void MainWindow_ReconnectDoesNotAwaitArchiveReregistration()
    {
        var root = FindRepoRoot();
        var source = File.ReadAllText(Path.Combine(root, "SimpleFile.App", "MainWindow.xaml.cs"));
        var wiring = MethodBody(source, "private void OnClientReplaced()");

        Assert.Contains("ReregisterArchiveEnginesAsync(", wiring);
        Assert.Matches(@"_\s*=\s*PluginIntegrationController\.ObserveAsync\(\s*manager\.ReregisterArchiveEnginesAsync\(", wiring);
        Assert.DoesNotMatch(@"\bawait\b[^;]*ReregisterArchiveEnginesAsync\(", wiring);
        Assert.DoesNotContain("await ", wiring);

        // Only local-service operations are interrupted. Plugin jobs keep running.
        var body = MethodBody(source, "private void OnServiceDisconnected(");
        Assert.Contains("_transfer?.ResetForServiceRestart();", body);
        Assert.DoesNotContain("_transfer?.Reset();", body);
    }

    private static string ReadMainWindowSource(string appRoot)
    {
        return string.Join(
            Environment.NewLine,
            Directory.EnumerateFiles(appRoot, "MainWindow*.cs")
                .OrderBy(Path.GetFileName)
                .Select(File.ReadAllText));
    }

    private static string ReadPreviewPresenterSource(string appRoot)
    {
        return string.Join(
            Environment.NewLine,
            Directory.EnumerateFiles(appRoot, "PreviewPresenter*.cs")
                .OrderBy(Path.GetFileName)
                .Select(File.ReadAllText));
    }

    private static string ReadSettingsWindowSource(string appRoot)
    {
        return string.Join(
            Environment.NewLine,
            Directory.EnumerateFiles(appRoot, "SettingsWindow*.cs")
                .OrderBy(Path.GetFileName)
                .Select(File.ReadAllText));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        var index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count += 1;
            index += value.Length;
        }

        return count;
    }
}
