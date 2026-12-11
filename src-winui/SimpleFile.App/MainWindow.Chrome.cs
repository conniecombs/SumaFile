using System.Collections.ObjectModel;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.Graphics;
using Windows.System;
using Windows.UI;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private void UpdateDualPaneButton(bool dualPaneEnabled)
    {
        var label = dualPaneEnabled ? "Close right pane" : "Open second pane";
        AutomationProperties.SetName(DualPaneButton, label);
        ToolTipService.SetToolTip(DualPaneButton, $"{label} (F6)");
    }

    private void RebuildBreadcrumbs(StackPanel host, IReadOnlyList<BreadcrumbSegment> crumbs, PaneId pane)
    {
        var key = string.Join('\u001f', crumbs.Select(crumb => crumb.Path + "=" + crumb.Label));
        if (Equals(host.Tag, key) && host.Children.Count > 0)
        {
            return;
        }

        host.Tag = key;
        host.Children.Clear();
        var lastIndex = crumbs.Count - 1;
        for (var index = 0; index < crumbs.Count; index++)
        {
            var segment = crumbs[index];
            var isLast = index == lastIndex;
            var button = new Button
            {
                Content = segment.Label,
                Tag = new PanePath(pane, segment.Path),
                Style = ChromeStyle("SfBreadcrumbButtonStyle"),
                FontWeight = isLast ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = Brush(isLast ? "SfTextPrimaryBrush" : "SfTextMutedBrush"),
            };
            button.Click += OnBreadcrumbClick;
            AttachPathDropTarget(button);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, $"Navigate to {segment.Label}");
            host.Children.Add(button);
            if (!isLast)
            {
                host.Children.Add(new FontIcon
                {
                    Glyph = "\uE76C",
                    FontSize = 8,
                    FontFamily = new FontFamily("Segoe Fluent Icons"),
                    Foreground = Brush("SfTextMutedBrush"),
                    Margin = new Thickness(2, 0, 2, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0.7,
                });
            }
        }
    }

    private void RebuildTabs(StackPanel host, ExplorerPane pane, PaneId paneId)
    {
        // A pane's last tab has no close glyph in dual-pane mode (closing it would close the pane).
        var hideLastClose = pane.Tabs.Count == 1 && _workspace?.DualPaneEnabled == true;
        var key = string.Join(
            '\u001f',
            pane.Tabs.Select(tab => $"{tab.Id}:{tab.Path}:{tab.Id == pane.ActiveTabId}"))
            + $"|{hideLastClose}";
        if (Equals(host.Tag, key) && host.Children.Count > 0)
        {
            return;
        }

        host.Tag = key;
        host.Children.Clear();
        foreach (var tab in pane.Tabs)
        {
            var isActive = tab.Id == pane.ActiveTabId;
            var tabId = new PaneTab(paneId, tab.Id);
            var select = new Button
            {
                Style = ChromeStyle("SfTabItemStyle"),
                Tag = tabId,
                Padding = new Thickness(8, 3, 6, 3),
                HorizontalAlignment = HorizontalAlignment.Left,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children =
                    {
                        new FontIcon
                        {
                            Glyph = "\uE8B7",
                            FontSize = 12,
                            FontFamily = new FontFamily("Segoe Fluent Icons"),
                            Foreground = Brush(isActive ? "SfTextPrimaryBrush" : "SfTextMutedBrush"),
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                        new TextBlock
                        {
                            Text = tab.Title,
                            MaxWidth = 140,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            VerticalAlignment = VerticalAlignment.Center,
                            FontSize = 12,
                            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
                        },
                    },
                },
            };
            ToolTipService.SetToolTip(select, tab.Path);
            select.Click += OnTabClick;
            select.PointerPressed += OnTabPointerPressed;
            select.KeyDown += OnTabKeyDown;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(select, $"Tab {tab.Title}");
            select.ContextFlyout = CreateTabContextFlyout(tabId, tab.Path);

            var tabParts = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                Children = { select },
            };
            if (!hideLastClose)
            {
                tabParts.Children.Add(CreateTabCloseButton(tabId, tab.Title));
            }

            var chrome = new Border
            {
                Tag = tabId,
                Background = isActive ? Brush("SfBgSelectedBrush") : Brush("SfTransparentBrush"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(2, 1, 2, 1),
                Child = tabParts,
            };
            chrome.PointerPressed += OnTabPointerPressed;
            AttachTabGestures(select, chrome);
            host.Children.Add(chrome);
        }

        var add = new Button
        {
            Style = ChromeStyle("SfToolbarButtonStyle"),
            Content = new FontIcon
            {
                Glyph = "\uE710",
                FontSize = 11,
                FontFamily = new FontFamily("Segoe Fluent Icons"),
            },
            Tag = paneId,
        };
        ToolTipService.SetToolTip(add, "New tab");
        add.Click += OnNewTabClick;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(add, "New tab");
        host.Children.Add(add);
    }

    /// <summary>Right-click menu for a tab: Close, Close other tabs, Close tabs to the right,
    /// Duplicate tab, Open in other pane, Copy path.</summary>
    private MenuFlyout CreateTabContextFlyout(PaneTab tabId, string path)
    {
        var flyout = new MenuFlyout();
        var closeOthers = CreateTabMenuItem("Close other tabs", null, () => CloseOtherTabsAsync(tabId));
        var closeRight = CreateTabMenuItem("Close tabs to the right", null, () => CloseTabsToTheRightAsync(tabId));
        var openOther = CreateTabMenuItem("Open in other pane", "\uE8A0", () => OpenTabInOtherPaneAsync(tabId, path));
        var copyPath = CreateTabMenuItem("Copy path", "\uE16F", () =>
        {
            CopyTabPathToClipboard(path);
            return Task.CompletedTask;
        });
        flyout.Items.Add(CreateTabMenuItem("Close", "\uE711", () => CloseTabFromMenuAsync(tabId)));
        flyout.Items.Add(closeOthers);
        flyout.Items.Add(closeRight);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(CreateTabMenuItem("Duplicate tab", "\uE8C8", () => DuplicateTabAsync(tabId, path)));
        flyout.Items.Add(openOther);
        flyout.Items.Add(copyPath);
        flyout.Opening += (_, _) =>
        {
            var tabs = _workspace?.Pane(tabId.Pane).Tabs;
            var count = tabs?.Count ?? 0;
            var index = tabs?.FindIndex(tab => tab.Id == tabId.TabId) ?? -1;
            closeOthers.IsEnabled = count > 1;
            closeRight.IsEnabled = index >= 0 && index < count - 1;
            openOther.IsEnabled = !string.IsNullOrEmpty(path);
            copyPath.IsEnabled = !string.IsNullOrEmpty(path);
        };
        return flyout;
    }

    private MenuFlyoutItem CreateTabMenuItem(string text, string? glyph, Func<Task> action)
    {
        var item = new MenuFlyoutItem { Text = text };
        if (glyph is not null)
        {
            item.Icon = new FontIcon { Glyph = glyph, FontFamily = new FontFamily("Segoe Fluent Icons") };
        }

        item.Click += async (_, _) => await RunUiActionAsync("Tab", action);
        return item;
    }

    private Task CloseTabFromMenuAsync(PaneTab tabId) =>
        _workspace?.CloseTabAsync(tabId.TabId, tabId.Pane) ?? Task.CompletedTask;

    private async Task CloseOtherTabsAsync(PaneTab tabId)
    {
        var workspace = _workspace;
        if (workspace is null)
        {
            return;
        }

        var others = workspace.Pane(tabId.Pane).Tabs
            .Where(tab => tab.Id != tabId.TabId)
            .Select(tab => tab.Id)
            .ToList();
        if (others.Count == 0)
        {
            return;
        }

        await workspace.SwitchToTabAsync(tabId.TabId, tabId.Pane);
        foreach (var id in others)
        {
            await workspace.CloseTabAsync(id, tabId.Pane);
        }
    }

    private async Task CloseTabsToTheRightAsync(PaneTab tabId)
    {
        var workspace = _workspace;
        if (workspace is null)
        {
            return;
        }

        var pane = workspace.Pane(tabId.Pane);
        var index = pane.Tabs.FindIndex(tab => tab.Id == tabId.TabId);
        if (index < 0 || index >= pane.Tabs.Count - 1)
        {
            return;
        }

        var right = pane.Tabs.Skip(index + 1).Select(tab => tab.Id).ToList();
        if (pane.ActiveTabId is { } active && right.Contains(active))
        {
            await workspace.SwitchToTabAsync(tabId.TabId, tabId.Pane);
        }

        foreach (var id in right)
        {
            await workspace.CloseTabAsync(id, tabId.Pane);
        }
    }

    private Task DuplicateTabAsync(PaneTab tabId, string path) =>
        _workspace?.OpenNewTabAsync(tabId.Pane, string.IsNullOrEmpty(path) ? null : path) ?? Task.CompletedTask;

    private Task OpenTabInOtherPaneAsync(PaneTab tabId, string path)
    {
        var workspace = _workspace;
        if (workspace is null || string.IsNullOrEmpty(path))
        {
            return Task.CompletedTask;
        }

        // OpenInOtherPaneAsync targets the pane opposite the active one.
        workspace.ActivatePane(tabId.Pane);
        return workspace.OpenInOtherPaneAsync(path, isDirectory: true);
    }

    private void CopyTabPathToClipboard(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(path);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
        SetStatusText("Path copied");
    }

    private Button CreateTabCloseButton(PaneTab tabId, string title)
    {
        var close = new Button
        {
            Style = ChromeStyle("SfSidebarIconButtonStyle"),
            Width = 20,
            Height = 20,
            MinWidth = 20,
            MinHeight = 20,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Content = new FontIcon
            {
                Glyph = "\uE711",
                FontSize = 9,
                FontFamily = new FontFamily("Segoe Fluent Icons"),
            },
            Tag = tabId,
        };
        close.Click += OnTabCloseClick;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(close, $"Close tab {title}");
        return close;
    }

    private void UpdateSidebarEmptyStates()
    {
        if (_workspace is null)
        {
            return;
        }

        FolderTreeEmptyText.Visibility = _workspace.FolderTreeRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BookmarksEmptyText.Visibility = _workspace.Bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentsEmptyText.Visibility = _workspace.RecentPaths.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SmartFoldersEmptyText.Visibility = _workspace.SmartFolders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TagsEmptyText.Visibility = _workspace.AllTags.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearRecentsButton.IsEnabled = _workspace.RecentPaths.Count > 0;
    }

    private void ApplySidebarSectionVisibility()
    {
        if (_workspace is null)
        {
            return;
        }

        var settings = _workspace.Settings;
        QuickAccessSection.Visibility = SidebarSectionVisibility.QuickAccess(settings) ? Visibility.Visible : Visibility.Collapsed;
        FolderTreeSection.Visibility = SidebarSectionVisibility.FolderTree(settings, _workspace.FolderTreeRows.Count) ? Visibility.Visible : Visibility.Collapsed;
        BookmarksSection.Visibility = SidebarSectionVisibility.Bookmarks(settings) ? Visibility.Visible : Visibility.Collapsed;
        RecentSection.Visibility = SidebarSectionVisibility.Recent(settings, _workspace.RecentPaths.Count) ? Visibility.Visible : Visibility.Collapsed;
        SmartFoldersSection.Visibility = SidebarSectionVisibility.SmartFolders(settings, _workspace.SmartFolders.Count, _search?.IsActive == true)
            ? Visibility.Visible
            : Visibility.Collapsed;
        TagsSection.Visibility = SidebarSectionVisibility.Tags(settings, _workspace.AllTags.Count, _workspace.ActiveTagFilter is not null)
            ? Visibility.Visible
            : Visibility.Collapsed;

        QuickAccessList.Visibility = _quickAccessCollapsed ? Visibility.Collapsed : Visibility.Visible;
        DriveList.Visibility = _myPcCollapsed ? Visibility.Collapsed : Visibility.Visible;
        TagsEmptyText.Visibility = _tagsCollapsed || _workspace.AllTags.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        TagsList.Visibility = _tagsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        ApplyPluginSectionCollapse();
    }

    private void ApplySidebarLayout()
    {
        if (_workspace is null)
        {
            return;
        }

        var settings = _workspace.Settings;
        settings.SidebarWidth = UiSettings.NormalizeSidebarWidth(settings.SidebarWidth);
        if (settings.SidebarVisible)
        {
            SidebarColumn.MinWidth = UiSettings.SidebarMinWidth;
            SidebarColumn.MaxWidth = UiSettings.SidebarMaxWidth;
            SidebarColumn.Width = new GridLength(settings.SidebarWidth);
            SidebarDividerColumn.Width = new GridLength(UiSettings.DualPaneDividerWidth);
            SidebarRoot.Visibility = Visibility.Visible;
            SidebarDivider.Visibility = Visibility.Visible;
        }
        else
        {
            SidebarColumn.MinWidth = 0;
            SidebarColumn.MaxWidth = 0;
            SidebarColumn.Width = new GridLength(0);
            SidebarDividerColumn.Width = new GridLength(0);
            SidebarRoot.Visibility = Visibility.Collapsed;
            SidebarDivider.Visibility = Visibility.Collapsed;
        }

        UpdateSidebarToggleButton(PrimarySidebarToggleButton, settings.SidebarVisible);
        // Showing the sidebar is one of the moments a plugin section's body may load.
        ActivateVisiblePluginSections();
    }

    private static void UpdateSidebarToggleButton(Button button, bool sidebarVisible)
    {
        ToolTipService.SetToolTip(button, sidebarVisible ? "Hide sidebar" : "Show sidebar");
    }

    private void HighlightSidebarTarget()
    {
        if (_workspace is null)
        {
            return;
        }

        var leftActive = !_workspace.DualPaneEnabled || _workspace.SidebarTarget == PaneId.Primary;
        SidebarLeftButton.Background = leftActive ? Brush("SfBgHoverBrush") : Brush("SfTransparentBrush");
        SidebarRightButton.Background = !leftActive ? Brush("SfBgHoverBrush") : Brush("SfTransparentBrush");
        SidebarLeftButton.Foreground = leftActive ? Brush("SfAccentBrush") : Brush("SfTextPrimaryBrush");
        SidebarRightButton.Foreground = !leftActive ? Brush("SfAccentBrush") : Brush("SfTextPrimaryBrush");
        SidebarLeftButton.FontWeight = leftActive ? FontWeights.SemiBold : FontWeights.Normal;
        SidebarRightButton.FontWeight = !leftActive ? FontWeights.SemiBold : FontWeights.Normal;
        AutomationProperties.SetName(SidebarLeftButton, leftActive ? "Sidebar target: left pane" : "Navigate left pane");
        AutomationProperties.SetName(SidebarRightButton, !leftActive ? "Sidebar target: right pane" : "Navigate right pane");
        ToolTipService.SetToolTip(SidebarLeftButton, leftActive ? "Sidebar opens folders in the left pane" : "Target the left pane");
        ToolTipService.SetToolTip(SidebarRightButton, !leftActive ? "Sidebar opens folders in the right pane" : "Target the right pane");
    }

    private void HighlightActivePane()
    {
        if (_workspace is null)
        {
            return;
        }

        var dual = _workspace.DualPaneEnabled;
        var primaryActive = !dual || _workspace.ActivePane == PaneId.Primary;
        var secondaryActive = dual && _workspace.ActivePane == PaneId.Secondary;

        PrimaryActivePaneRail.Visibility = dual && primaryActive ? Visibility.Visible : Visibility.Collapsed;
        SecondaryActivePaneRail.Visibility = secondaryActive ? Visibility.Visible : Visibility.Collapsed;
        PrimaryPaneCaption.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        SecondaryPaneCaption.Visibility = dual ? Visibility.Visible : Visibility.Collapsed;
        PrimaryPaneRoot.Background = Brush(!dual || primaryActive ? "SfBgPrimaryBrush" : "SfPaneInactiveBgBrush");
        SecondaryPaneRoot.Background = Brush(secondaryActive ? "SfBgPrimaryBrush" : "SfPaneInactiveBgBrush");
        PrimaryPaneHeader.Background = Brush(primaryActive ? "SfBgTertiaryBrush" : "SfBgSecondaryBrush");
        SecondaryPaneHeader.Background = Brush(secondaryActive ? "SfBgTertiaryBrush" : "SfBgSecondaryBrush");
        PrimaryPaneHeader.Opacity = !dual || primaryActive ? 1.0 : 0.78;
        SecondaryPaneHeader.Opacity = secondaryActive ? 1.0 : 0.78;
        PrimaryPathBar.BorderBrush = Brush(dual && primaryActive ? "SfActivePaneBorderBrush" : "SfBorderBrush");
        SecondaryPathBar.BorderBrush = Brush(secondaryActive ? "SfActivePaneBorderBrush" : "SfBorderBrush");
        PrimaryPaneCaptionText.Foreground = Brush(primaryActive ? "SfAccentBrush" : "SfTextMutedBrush");
        SecondaryPaneCaptionText.Foreground = Brush(secondaryActive ? "SfAccentBrush" : "SfTextMutedBrush");
        PrimaryPaneCaptionRail.Visibility = primaryActive ? Visibility.Visible : Visibility.Collapsed;
        SecondaryPaneCaptionRail.Visibility = secondaryActive ? Visibility.Visible : Visibility.Collapsed;
        ApplyPaneRoleChrome(PaneId.Primary, PrimaryPaneHeader, PrimaryPathBar, PrimaryPaneCaptionText);
        ApplyPaneRoleChrome(PaneId.Secondary, SecondaryPaneHeader, SecondaryPathBar, SecondaryPaneCaptionText);
    }

    private void ApplyPaneRoleChrome(PaneId pane, Grid header, Grid pathBar, TextBlock captionText)
    {
        if (_workspace is null)
        {
            return;
        }

        var text = PaneRoleFormatter.Format(
            pane,
            _workspace.ActivePane,
            _workspace.DualPaneEnabled,
            _workspace.Pane(pane).Path);
        captionText.Text = text.Caption;
        ToolTipService.SetToolTip(header, text.Tooltip);
        ToolTipService.SetToolTip(pathBar, text.Tooltip);
        AutomationProperties.SetName(header, text.AutomationName);
    }

    private void ApplyCaptionButtonColors(ElementTheme theme)
    {
        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        var light = theme switch
        {
            ElementTheme.Light => true,
            ElementTheme.Dark => false,
            _ => Application.Current.RequestedTheme == ApplicationTheme.Light,
        };
        if (light)
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(255, 32, 32, 32);
            titleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 32, 32, 32);
            titleBar.ButtonPressedForegroundColor = Color.FromArgb(255, 32, 32, 32);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 118, 118, 118);
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(26, 0, 0, 0);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(38, 0, 0, 0);
        }
        else
        {
            titleBar.ButtonForegroundColor = Color.FromArgb(255, 255, 255, 255);
            titleBar.ButtonHoverForegroundColor = Color.FromArgb(255, 255, 255, 255);
            titleBar.ButtonPressedForegroundColor = Color.FromArgb(255, 255, 255, 255);
            titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 158, 158, 158);
            titleBar.ButtonHoverBackgroundColor = Color.FromArgb(26, 255, 255, 255);
            titleBar.ButtonPressedBackgroundColor = Color.FromArgb(38, 255, 255, 255);
        }
    }

    /// <summary>
    /// Shows whether a sidebar section is collapsed. With <paramref name="section"/>, the button is also named
    /// for what a click does now: it kept the name "Collapse ..." while the section was collapsed, and a
    /// screen reader has only the name to go by.
    /// </summary>
    private static void SetExpandGlyph(Button button, bool collapsed, string? section = null)
    {
        if (button.Content is FontIcon icon)
        {
            icon.Glyph = collapsed ? "\uE76C" : "\uE70D";
        }

        if (section is not null)
        {
            AutomationProperties.SetName(button, (collapsed ? "Expand " : "Collapse ") + section);
        }
    }

    private void SyncSidebarCollapseStateFromSettings()
    {
        if (_workspace is null)
        {
            return;
        }

        _quickAccessCollapsed = _workspace.Settings.QuickAccessCollapsed;
        _myPcCollapsed = _workspace.Settings.MyPcCollapsed;
        _tagsCollapsed = _workspace.Settings.TagsCollapsed;
    }

    private void SyncQuickFilterFromWorkspace()
    {
        if (_workspace is null)
        {
            return;
        }

        // The omnibar shows the active pane's filter while in Filter mode.
        SyncOmnibarFromWorkspace();
    }

    private static T? ChromeResource<T>(string key) where T : class
    {
        return Application.Current.Resources.TryGetValue(key, out var value) && value is T resource
            ? resource
            : null;
    }

    private static Style? ChromeStyle(string key) => ChromeResource<Style>(key);

    /// <summary>
    /// Plain buttons that act as toggles: reflect the state in the accessible name, the tooltip
    /// and a selected background so sighted and screen-reader users both see what is open.
    /// </summary>
    private void SetToggleChromeState(Button button, bool isOn, string onName, string offName)
    {
        var name = isOn ? onName : offName;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name);
        ToolTipService.SetToolTip(button, name);
        button.Background = isOn
            ? Brush("SfBgSelectedBrush")
            : new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private Brush Brush(string key)
    {
        return ThemeResourceLookup.Brush(RootGrid, key);
    }

    private void ApplyFileListViewPresentation()
    {
        if (_workspace is null)
        {
            return;
        }

        var primaryView = EffectiveFileListViewForPane(PaneId.Primary);
        var primaryIconSize = _workspace.IconSizeFor(PaneId.Primary);
        var secondaryView = EffectiveFileListViewForPane(PaneId.Secondary);
        var secondaryIconSize = _workspace.IconSizeFor(PaneId.Secondary);
        FileListViewHost.Apply(PaneId.Primary, primaryView, primaryIconSize);
        FileListViewHost.Apply(PaneId.Secondary, secondaryView, secondaryIconSize);

        PrimaryColumnHeader.Visibility = primaryView == "details" ? Visibility.Visible : Visibility.Collapsed;
        SecondaryColumnHeader.Visibility = secondaryView == "details" ? Visibility.Visible : Visibility.Collapsed;

        ApplyFileListPresentation(PrimaryFileList, primaryView, primaryIconSize);
        ApplyFileListPresentation(SecondaryFileList, secondaryView, secondaryIconSize);
        ApplyFileListSurfaceVisibility(PaneId.Primary, primaryView);
        ApplyFileListSurfaceVisibility(PaneId.Secondary, secondaryView);
    }

    private string EffectiveFileListViewForPane(PaneId pane)
    {
        if (_workspace is null)
        {
            return UiSettings.NormalizeDefaultView(null);
        }

        // Details remains Details when a pane narrows. Compact column widths and
        // the synchronized horizontal scrollbar handle overflow without changing views.
        return _workspace.ViewFor(pane);
    }

    private double FileViewportWidthForPane(PaneId pane, double fallbackWidth = 0)
    {
        var viewport = pane == PaneId.Secondary ? SecondaryFileViewport : PrimaryFileViewport;
        var width = viewport.ActualWidth > 0 ? viewport.ActualWidth : fallbackWidth;
        if (width > 0)
        {
            return width;
        }

        var root = pane == PaneId.Secondary ? SecondaryPaneRoot : PrimaryPaneRoot;
        return root.ActualWidth;
    }

    private static double DetailsContentWidth(ColumnLayout columns) =>
        columns.VisibleWidth + 10;

    private void ApplyFileListSurfaceVisibility(PaneId pane, string view)
    {
        var details = string.Equals(view, "details", StringComparison.Ordinal);
        var detailsList = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        var list = pane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;
        detailsList.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        list.Visibility = details ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ApplyFileListPresentation(ListView list, string view, int iconSize)
    {
        var usesTiles = view == "tiles";
        var usesDetails = view == "details";
        var itemStyleKey = usesTiles
            ? "SfFileTileItemStyle"
            : usesDetails
                ? "SfFileDetailsItemStyle"
                : "SfFileListItemStyle";
        var itemsPanelKey = usesTiles ? "SfWrapItemsPanelTemplate" : "SfStackItemsPanelTemplate";

        var style = usesTiles ? TileItemStyleFor(iconSize) : ChromeStyle(itemStyleKey);
        if (style is not null && !ReferenceEquals(list.ItemContainerStyle, style))
        {
            list.ItemContainerStyle = style;
        }

        var itemsPanel = ChromeResource<ItemsPanelTemplate>(itemsPanelKey);
        if (itemsPanel is not null && !ReferenceEquals(list.ItemsPanel, itemsPanel))
        {
            list.ItemsPanel = itemsPanel;
        }

        list.Loaded -= OnTileFileListLoaded;
        if (usesTiles)
        {
            list.Loaded += OnTileFileListLoaded;
            ApplyTileItemsPanelMetrics(list, iconSize);
        }

        list.Padding = usesTiles
            ? new Thickness(6, 6, 2, 6)
            : usesDetails
                ? new Thickness(10, 4, 0, 6)
                : new Thickness(2, 4, 2, 6);
        ScrollViewer.SetHorizontalScrollBarVisibility(
            list,
            ScrollBarVisibility.Disabled);
        ScrollViewer.SetHorizontalScrollMode(
            list,
            ScrollMode.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        list.Loaded -= OnFileListLoadedResetHiddenHorizontalScroll;
        list.Loaded += OnFileListLoadedResetHiddenHorizontalScroll;
        ResetHiddenListHorizontalScroll(list);
        list.ContainerContentChanging -= OnFileListContainerContentChanging;
        if (usesDetails)
        {
            list.ContainerContentChanging += OnFileListContainerContentChanging;
        }
    }

    private void OnFileListLoadedResetHiddenHorizontalScroll(object sender, RoutedEventArgs e)
    {
        if (sender is ListView list)
        {
            ResetHiddenListHorizontalScroll(list);
        }
    }

    private Style? TileItemStyleFor(int iconSize)
    {
        var normalized = UiSettings.NormalizeIconSize(iconSize);
        if (_tileItemStyles.TryGetValue(normalized, out var cached))
        {
            return cached;
        }

        var baseStyle = ChromeStyle("SfFileTileItemStyle");
        if (baseStyle is null)
        {
            return null;
        }

        var style = new Style(typeof(ListViewItem))
        {
            BasedOn = baseStyle,
        };
        style.Setters.Add(new Setter(FrameworkElement.WidthProperty, FileTileLayoutMetrics.ContainerWidthFor(normalized)));
        _tileItemStyles[normalized] = style;
        return style;
    }

    private void OnTileFileListLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListView list || _workspace is null)
        {
            return;
        }

        var pane = ReferenceEquals(list, SecondaryFileList) ? PaneId.Secondary : PaneId.Primary;
        if (_workspace.ViewFor(pane) == "tiles")
        {
            ApplyTileItemsPanelMetrics(list, _workspace.IconSizeFor(pane));
        }
    }

    private void ApplyTileItemsPanelMetrics(ListView list, int iconSize, bool deferIfMissing = true)
    {
        if (FindDescendant<ItemsWrapGrid>(list) is { } panel)
        {
            ApplyTileItemsPanelMetrics(panel, iconSize);
            return;
        }

        if (deferIfMissing)
        {
            _ = DispatcherQueue.TryEnqueue(() => ApplyTileItemsPanelMetrics(list, iconSize, deferIfMissing: false));
        }
    }

    private static void ApplyTileItemsPanelMetrics(ItemsWrapGrid panel, int iconSize)
    {
        SetPanelDimension(panel.ItemWidth, FileTileLayoutMetrics.ContainerWidthFor(iconSize), value => panel.ItemWidth = value);
        SetPanelDimension(panel.ItemHeight, FileTileLayoutMetrics.ContainerHeightFor(iconSize), value => panel.ItemHeight = value);
    }

    private static void SetPanelDimension(double current, double next, Action<double> assign)
    {
        if (double.IsNaN(current) || Math.Abs(current - next) > 0.1)
        {
            assign(next);
        }
    }

    private void OnFileListContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer is ListViewItem item)
        {
            var pane = ReferenceEquals(sender, SecondaryFileList) ? PaneId.Secondary : PaneId.Primary;
            var viewport = pane == PaneId.Secondary ? SecondaryFileViewport : PrimaryFileViewport;
            var viewportWidth = Math.Max(1, viewport.ActualWidth > 0 ? viewport.ActualWidth : sender.ActualWidth);
            item.Width = viewportWidth;
            item.MinWidth = 0;
            item.HorizontalAlignment = HorizontalAlignment.Left;
        }
    }

    private void ApplyFileListThumbnailPolicy()
    {
        if (_workspace is null)
        {
            FileListThumbnailHost.ApplyPolicy(PaneId.Primary, enabled: false);
            FileListThumbnailHost.ApplyPolicy(PaneId.Secondary, enabled: false);
            return;
        }

        FileListThumbnailHost.ApplyPolicy(
            PaneId.Primary,
            ShouldUseFileListThumbnails(PrimaryFiles));
        FileListThumbnailHost.ApplyPolicy(
            PaneId.Secondary,
            ShouldUseFileListThumbnails(SecondaryFiles));
    }

    private bool ShouldUseFileListThumbnails(IEnumerable<FileRow> rows)
    {
        if (_workspace is null)
        {
            return false;
        }

        var entries = rows
            .Take(EntryPresentation.DefaultProgressiveViewportCount)
            .Select(row => new FileEntry
            {
                Name = row.Name,
                Path = row.Path,
                IsDir = row.IsDir,
                Extension = row.Extension,
            });
        return MediaFolder.IsMediaFolder(entries, _workspace.Settings.PhotoFolderImageThreshold);
    }

    private Task<byte[]> LoadFileListImageThumbnailAsync(string path, uint size, CancellationToken cancellationToken)
    {
        var fileOps = _workspace?.FileOps
            ?? throw new InvalidOperationException("File operations are not available.");
        return fileOps.GenerateThumbnailAsync(path, size, cancellationToken);
    }

    private Task<byte[]> LoadFileListVideoThumbnailAsync(string path, uint size, int positionPercent, CancellationToken cancellationToken)
    {
        var fileOps = _workspace?.FileOps
            ?? throw new InvalidOperationException("File operations are not available.");
        return fileOps.GenerateVideoThumbnailAsync(path, size, positionPercent, cancellationToken);
    }

    private static void SelectRow(
        ListView list,
        ObservableCollection<FileRow> rows,
        string? path,
        bool replaceSelection = false)
    {
        var several = list.SelectionMode != ListViewSelectionMode.Single && list.SelectedItems.Count > 1;
        if (several && !replaceSelection)
        {
            return;
        }

        var row = path is null ? null : rows.FirstOrDefault(row => PathRules.PathsEqual(row.Path, path));
        if (several)
        {
            // Assigning SelectedItem alone leaves the other selected rows as they are.
            list.SelectedItems.Clear();
        }

        list.SelectedItem = row;
        if (replaceSelection && row is not null)
        {
            list.ScrollIntoView(row);
        }
    }

    /// <summary>
    /// Shows <paramref name="path"/> as the selected row. A background sync leaves a
    /// multi-selection alone; <paramref name="replaceSelection"/> is for a deliberate move to one
    /// item, such as type-ahead.
    /// </summary>
    private void SelectRow(PaneId pane, string? path, bool replaceSelection = false)
    {
        var rows = pane == PaneId.Secondary ? SecondaryFiles : PrimaryFiles;
        var list = pane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;
        var details = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        SelectRow(list, rows, path, replaceSelection);
        details.SelectPath(path, replaceSelection);
    }

    private HashSet<string>? _activeSyncCutPaths;

    private FileRow ToFileRow(FileEntry entry) =>
        ToFileRow(entry, _workspace?.Normalize(_workspace.ActivePane) ?? PaneId.Primary);

    private FileRow ToFileRow(FileEntry entry, PaneId pane)
    {
        var cut = _activeSyncCutPaths is not null
            ? _activeSyncCutPaths.Contains(entry.Path)
            : (_workspace?.Clipboard is { Operation: ClipboardOperation.Cut, HasItems: true } clipboard
                && clipboard.SourcePaths.Any(path => PathRules.PathsEqual(path, entry.Path)));
        // The row badge shows the first tag; every tag is kept in FileTags.
        Tag? tag = null;
        if (_workspace?.FileTags.TryGetValue(entry.Path, out var tags) == true && tags.Length > 0)
        {
            tag = tags[0];
        }

        var row = FileRow.From(entry, cut, tag, pane);
        // The pane's plugin decorations, merged by the coordinator; a row no plugin decorates keeps the empty defaults.
        var decorations = _workspace?.Pane(pane).Decorations ?? PaneDecorations.Empty;
        if (decorations.For(entry.Path) is { } decoration)
        {
            row.DecorationText = decoration.Text;
            row.DecorationBrushKey = decoration.BrushKey ?? "";
            row.DecorationTooltip = decoration.Tooltip ?? "";
            row.DecorationPlugins = decorations.PluginsFor([entry.Path]);
        }

        return row;
    }

    private FileRow SearchRowFrom(SearchResult result, PaneId pane)
    {
        return ToFileRow(new FileEntry
        {
            Name = result.Name,
            Path = result.Path,
            IsDir = result.IsDir,
            Size = result.Size,
            Modified = result.Modified,
            Extension = result.Extension,
        }, pane);
    }

    private void UpdateEmptyStates()
    {
        UpdatePaneContextBars();
        if (_workspace is null)
        {
            return;
        }

        SetEmptyState(
            PrimaryEmptyState,
            PrimaryEmptyTitle,
            PrimaryEmptyHint,
            PrimaryFiles.Count,
            _workspace.Primary,
            _search?.IsActiveForPane(PaneId.Primary) == true);
        SetEmptyState(
            SecondaryEmptyState,
            SecondaryEmptyTitle,
            SecondaryEmptyHint,
            SecondaryFiles.Count,
            _workspace.Secondary,
            _search?.IsActiveForPane(PaneId.Secondary) == true);
    }

    private void SetEmptyState(FrameworkElement host, TextBlock title, TextBlock hint, int count, ExplorerPane pane, bool searching)
    {
        var error = _workspace is not null && pane.Id == _workspace.ActivePane
            ? _workspace.ErrorMessage
            : null;
        var state = EmptyPaneState.Resolve(
            count,
            pane.Entries.Count,
            pane.ListingInProgress,
            searching,
            error,
            _workspace?.FilterQueryFor(pane.Id),
            _workspace?.ShowHiddenFiles ?? false,
            pane.Path,
            newFolderShortcut: ShortcutLabelFor("new-folder") ?? "",
            toggleHiddenShortcut: ShortcutLabelFor("toggle-hidden") ?? "",
            activeLabelFilter: ActiveLabelName());
        host.Visibility = state.Visible ? Visibility.Visible : Visibility.Collapsed;
        if (!state.Visible)
        {
            return;
        }

        title.Text = state.Title;
        hint.Text = state.Hint;
        hint.Visibility = string.IsNullOrEmpty(state.Hint) ? Visibility.Collapsed : Visibility.Visible;
    }

    private static bool ReplaceIfChanged<T>(
        ObservableCollection<T> target,
        IReadOnlyList<T> source,
        Func<T, T, bool> same)
    {
        return ListReplace.Apply(target, source, same);
    }

    private static bool SameFileRow(FileRow left, FileRow right) =>
        left.Path == right.Path
        && left.Name == right.Name
        && left.IsDir == right.IsDir
        && left.IsCut == right.IsCut
        && left.Size == right.Size
        && left.ItemsText == right.ItemsText
        && left.ModifiedText == right.ModifiedText
        && left.CreatedText == right.CreatedText
        && left.AccessedText == right.AccessedText
        && left.AttributesText == right.AttributesText
        && left.SizeText == right.SizeText
        && left.SameLazyCells(right)
        && left.TypeText == right.TypeText
        && left.ExtensionText == right.ExtensionText
        && left.DecorationText == right.DecorationText
        && left.DecorationBrushKey == right.DecorationBrushKey
        && left.DecorationTooltip == right.DecorationTooltip
        && left.DecorationPlugins.SetEquals(right.DecorationPlugins)
        && left.SymlinkText == right.SymlinkText
        && left.LinkKind == right.LinkKind
        && left.LinkState == right.LinkState
        && left.LinkText == right.LinkText
        && left.LinkBadge == right.LinkBadge
        && left.IsHidden == right.IsHidden
        && left.PathText == right.PathText
        && left.ParentText == right.ParentText
        && left.TagColor == right.TagColor
        && left.Icon == right.Icon
        && left.Pane == right.Pane;

    private static bool SameDriveRow(DriveRow left, DriveRow right) =>
        left.Path == right.Path
        && left.Name == right.Name
        && left.IsActive == right.IsActive
        && left.Description == right.Description
        && left.Badge == right.Badge
        && left.UsageText == right.UsageText
        && left.ShowUsage == right.ShowUsage
        && Math.Abs(left.UsedPercent - right.UsedPercent) < 0.5
        && left.Icon == right.Icon;

    private static bool SameQuickAccessRow(QuickAccessRow left, QuickAccessRow right) =>
        left.Command == right.Command
        && left.Name == right.Name
        && left.Path == right.Path
        && left.Icon == right.Icon;

    private static void BindItemsSource(ListView list, object? items)
    {
        if (!ReferenceEquals(list.ItemsSource, items))
        {
            list.ItemsSource = items;
        }
    }

}

