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
        var link = PrimaryPane.LinkButton;
        link.Visibility = dualPaneEnabled ? Visibility.Visible : Visibility.Collapsed;
        var enabled = _workspace?.PanesLinked == true;
        var command = enabled ? "Unlink panes" : "Link panes";
        var action = enabled ? "Follow matching folders in both panes. Markers show differences in name, kind, size and time."
            : "Follow matching subfolders and show differences in the two listings.";
        PrimaryPane.LinkText.Text = enabled ? "Linked" : "Link";
        link.Foreground = Brush(enabled ? "SfAccentBrush" : "SfTextMutedBrush");
        link.Background = Brush(enabled ? "SfAccentSoftBrush" : "SfTransparentBrush");
        AutomationProperties.SetName(link, command);
        ToolTipService.SetToolTip(link, $"{WithShortcutSuffix(command, "link-panes")}\n{action}");
        var label = dualPaneEnabled ? "Close right pane" : "Open second pane";
        AutomationProperties.SetName(DualPaneButton, label);
        ToolTipService.SetToolTip(DualPaneButton, $"{label} (F6)");
    }

    private async Task TogglePaneLinkAsync()
    {
        if (_workspace is not { } workspace) return;
        if (!workspace.DualPaneEnabled) await workspace.ToggleDualPaneAsync();
        if (!workspace.SetPanesLinked(!workspace.PanesLinked))
            SetStatusText("Open two filesystem folders before linking panes.");
    }

    private sealed record BreadcrumbState(
        double Width, IReadOnlyList<BreadcrumbSegment> Crumbs, double[] Sizes, int FirstTail);

    private readonly TextBlock _crumbMeasure = new() { FontSize = 13 };

    private double MeasureCrumb(string text, bool last)
    {
        _crumbMeasure.Text = text;
        _crumbMeasure.FontWeight = last ? FontWeights.SemiBold : FontWeights.Normal;
        _crumbMeasure.Measure(new Windows.Foundation.Size(double.PositiveInfinity, 30));
        return Math.Ceiling(_crumbMeasure.DesiredSize.Width) + 14;
    }

    private void RebuildBreadcrumbs(StackPanel host, IReadOnlyList<BreadcrumbSegment> crumbs, PaneId pane)
    {
        var scroller = pane == PaneId.Primary ? PrimaryBreadcrumbScroller : SecondaryBreadcrumbScroller;
        var width = Math.Floor(scroller.ActualWidth / 4) * 4;
        var lastIndex = crumbs.Count - 1;
        if (lastIndex < 0)
        {
            if (host.Children.Count > 0) host.Children.Clear();
            host.Tag = null;
            return;
        }

        var prior = host.Tag as BreadcrumbState;
        var shared = 0;
        if (prior is not null)
        {
            while (shared < Math.Min(prior.Crumbs.Count, crumbs.Count)
                && crumbs[shared].Path == prior.Crumbs[shared].Path
                && crumbs[shared].Label == prior.Crumbs[shared].Label) shared++;
            if (prior.Width == width && shared == crumbs.Count && shared == prior.Crumbs.Count) return;
        }

        // Reuse the measured prefix and visible buttons across changes of
        // depth too. A former leaf can now be a normal-weight parent.
        var sizes = new double[crumbs.Count];
        for (var index = 0; index <= lastIndex; index++)
            sizes[index] = index < shared && (index == lastIndex) == (index == prior!.Crumbs.Count - 1)
                ? prior.Sizes[index] : MeasureCrumb(crumbs[index].Label, index == lastIndex);
        var subfolders = System.IO.Path.IsPathFullyQualified(crumbs[lastIndex].Path)
            && !PathRules.IsRecycleBinPath(crumbs[lastIndex].Path);
        var layout = BreadcrumbLayout.Fit(sizes, (width > 0 ? width : 480) - (subfolders ? BreadcrumbLayout.ArrowWidth : 0));
        int slot = 0;
        UIElement? Existing() => slot < host.Children.Count ? host.Children[slot] : null;
        void Place(UIElement child)
        {
            if (!ReferenceEquals(child, Existing()))
            {
                if (Existing() is Button { Flyout: { IsOpen: true } old }) old.Hide();
                if (slot < host.Children.Count) host.Children.RemoveAt(slot);
                host.Children.Insert(slot, child);
            }
            slot++;
        }
        void Separator(int index)
        {
            if (!subfolders)
            {
                Place(Existing() as FontIcon ?? new FontIcon
                {
                    Glyph = "\uE76C", FontSize = 8, Width = BreadcrumbLayout.ArrowWidth,
                    Foreground = Brush("SfTextMutedBrush"), VerticalAlignment = VerticalAlignment.Center,
                });
                return;
            }
            var folder = crumbs[index];
            var next = index == lastIndex ? null : crumbs[index + 1].Label;
            var address = new FolderBranch(pane, folder.Path, next);
            if (Existing() is not Button { Tag: FolderBranch } arrow)
            {
                arrow = new Button
                {
                    Style = ChromeStyle("SfBreadcrumbButtonStyle"),
                    Width = BreadcrumbLayout.ArrowWidth, MinWidth = 0, Padding = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    Content = new FontIcon { Glyph = "\uE76C", FontSize = 9 },
                };
                arrow.Click += ShowFolderBranch;
            }
            if (!Equals(arrow.Tag, address))
            {
                arrow.Tag = address;
                var tip = $"Show folders in {folder.Label}";
                ToolTipService.SetToolTip(arrow, tip);
                AutomationProperties.SetName(arrow, tip);
            }
            Place(arrow);
        }

        for (var index = 0; index <= lastIndex; index++)
        {
            if (index == 1 && layout.Collapsed)
            {
                if (prior?.FirstTail == layout.FirstTail && shared >= layout.FirstTail
                    && Existing() is Button { Flyout: MenuFlyout } same)
                    Place(same);
                else
                    Place(ParentMenu(crumbs, pane, layout.FirstTail));
                Separator(layout.FirstTail - 1);
                index = layout.FirstTail;
            }

            var segment = crumbs[index];
            var isLast = index == lastIndex;
            if (Existing() is not Button { Content: TextBlock caption, Tag: PanePath } button)
            {
                caption = new TextBlock { FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis };
                button = new Button { Content = caption, Style = ChromeStyle("SfBreadcrumbButtonStyle") };
                button.Click += OnBreadcrumbClick;
                AttachPathDropTarget(button);
            }
            if (button.Tag is not PanePath address || address.Path != segment.Path || caption.Text != segment.Label)
            {
                caption.Text = segment.Label;
                button.Tag = new PanePath(pane, segment.Path);
                ToolTipService.SetToolTip(button, segment.Path);
                AutomationProperties.SetName(button, $"Navigate to {segment.Label}");
            }
            caption.FontWeight = isLast ? FontWeights.SemiBold : FontWeights.Normal;
            button.MaxWidth = Math.Max(1, index == 0 ? layout.RootWidth : isLast ? layout.LastWidth : sizes[index]);
            button.Foreground = Brush(isLast ? "SfTextPrimaryBrush" : index == 0 ? "SfAccentBrush" : "SfTextMutedBrush");
            Place(button);
            if (!isLast || subfolders) Separator(index);
        }
        while (host.Children.Count > slot)
        {
            if (host.Children[^1] is Button { Flyout: { IsOpen: true } old }) old.Hide();
            host.Children.RemoveAt(host.Children.Count - 1);
        }
        host.Tag = new BreadcrumbState(width, crumbs, sizes, layout.FirstTail);
    }

    private Button ParentMenu(IReadOnlyList<BreadcrumbSegment> crumbs, PaneId pane, int firstTail)
    {
        var flyout = new MenuFlyout();
        foreach (var hidden in crumbs.Skip(1).Take(firstTail - 1))
        {
            var entry = new MenuFlyoutItem { Text = hidden.Label, Tag = new PanePath(pane, hidden.Path) };
            ToolTipService.SetToolTip(entry, hidden.Path);
            entry.Click += async (_, _) =>
            {
                if (_workspace is not null)
                    await RunUiActionAsync("Breadcrumb", () => _workspace.NavigatePaneAsync(pane, hidden.Path));
            };
            flyout.Items.Add(entry);
        }
        var more = new Button
        {
            Style = ChromeStyle("SfBreadcrumbButtonStyle"), Content = "…", Width = BreadcrumbLayout.MoreWidth,
            Flyout = flyout, HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        AutomationProperties.SetName(more, $"Show {flyout.Items.Count} parent folders");
        ToolTipService.SetToolTip(more, "Show parent folders");
        return more;
    }

    private sealed record TabStripState(string Layout, List<TabCaption> Captions);

    private sealed class TabCaption(Button select, TextBlock label, Button? close)
    {
        private (string Path, string Caption, bool Named)? _location;

        public void Update(TabHeader tab)
        {
            if (_location == (tab.Path, tab.Caption, tab.Options.Label.Length != 0)) return;
            label.Text = tab.Caption;
            var flags = (tab.Pinned ? "Pinned · " : "") + (tab.Options.Locked ? "Locked · " : "");
            ToolTipService.SetToolTip(select, flags + tab.Path);
            var role = tab.Pinned ? "Pinned tab" : "Tab";
            var locked = tab.Options.Locked ? " · Locked" : "";
            var location = tab.Options.Label.Length == 0 ? "" : $" · {tab.Path}";
            AutomationProperties.SetName(select, $"{role} {tab.Caption}{locked}{location}");
            if (close is not null) AutomationProperties.SetName(close, $"Close tab {tab.Caption}");
            _location = (tab.Path, tab.Caption, tab.Options.Label.Length != 0);
        }
    }

    private void RebuildTabs(StackPanel host, PaneId paneId)
    {
        if (_workspace is not { } workspace) return;
        var pane = workspace.TabStrip(paneId);
        // A pane's last tab has no close glyph in dual-pane mode (closing it would close the pane).
        var parent = paneId == PaneId.Primary ? PrimaryPane : SecondaryPane;
        parent.TabFinder.Visibility = pane.Tabs.Count > 1 || pane.DualPane
            ? Visibility.Visible : Visibility.Collapsed;
        var hideLastClose = pane.Tabs.Count == 1 && pane.DualPane;
        var layout = string.Join(
            '\u001f',
            pane.Tabs.Select(tab => $"{tab.Id}:{tab.Pinned}:{tab.Options.Locked}:{tab.Options.Color}:{tab.Id == pane.ActiveTabId}"))
            + $"|{hideLastClose}";
        if (host.Tag is TabStripState prior && prior.Layout == layout && host.Children.Count == pane.Tabs.Count + 1)
        {
            // Navigating within a tab should preserve keyboard focus and avoid rebuilding
            // every tab, its context menu, and the new tab button.
            for (var i = 0; i < pane.Tabs.Count; i++) prior.Captions[i].Update(pane.Tabs[i]);
            return;
        }

        var captions = new List<TabCaption>(pane.Tabs.Count);
        host.Tag = new TabStripState(layout, captions);
        host.Children.Clear();
        foreach (var tab in pane.Tabs)
        {
            var isActive = tab.Id == pane.ActiveTabId;
            var tabId = new PaneTab(paneId, tab.Id);
            var label = new TextBlock
            {
                MaxWidth = 140,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
            };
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
                            Glyph = tab.Options.Locked ? "\uE72E" : tab.Pinned ? "\uE718" : "\uE8B7",
                            FontSize = 12,
                            FontFamily = new FontFamily("Segoe Fluent Icons"),
                            Foreground = tab.Options.Color.Length > 0 ? LabelItem.ColorBrush(tab.Options.Color)
                                : Brush(isActive ? "SfTextPrimaryBrush" : "SfTextMutedBrush"),
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                        label,
                    },
                },
            };
            select.Click += OnTabClick;
            select.PointerPressed += OnTabPointerPressed;
            select.KeyDown += OnTabKeyDown;
            select.ContextFlyout = CreateTabContextFlyout(tabId, tab.Path, tab.Pinned);

            var tabParts = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                Children = { select },
            };
            Button? close = null;
            if (!hideLastClose && !tab.Pinned)
            {
                close = CreateTabCloseButton(tabId);
                tabParts.Children.Add(close);
            }
            var caption = new TabCaption(select, label, close);
            caption.Update(tab);
            captions.Add(caption);

            var chrome = new Border
            {
                Tag = tabId,
                Background = isActive ? Brush("SfBgSelectedBrush") : Brush("SfTransparentBrush"),
                BorderThickness = new Thickness(0, 0, 0, 2),
                BorderBrush = Brush(isActive ? "SfAccentBrush" : "SfTransparentBrush"),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(2, 1, 2, 1),
                Child = tabParts,
            };
            chrome.PointerPressed += OnTabPointerPressed;
            AttachTabGestures(select, chrome);
            if (isActive)
                chrome.Loaded += (_, _) => RevealActiveTab(parent.TabScroller, chrome);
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
    private MenuFlyout CreateTabContextFlyout(PaneTab tabId, string path, bool pinned)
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
        var pin = CreateTabMenuItem(pinned ? "Unpin tab" : "Pin tab", pinned ? "\uE77A" : "\uE718", () =>
        {
            _workspace?.SetTabPinned(tabId.TabId, tabId.Pane, !pinned);
            return Task.CompletedTask;
        });
        var close = CreateTabMenuItem("Close", "\uE711", () => CloseTabFromMenuAsync(tabId));
        close.IsEnabled = !pinned;
        flyout.Items.Add(pin);
        flyout.Items.Add(CreateTabMenuItem("Customize tab…", "\uE771", () => EditTabAsync(tabId)));
        var find = CreateTabMenuItem("Find open tab…", "\uE721", FindTabAsync);
        flyout.Items.Add(find);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(close);
        flyout.Items.Add(closeOthers);
        flyout.Items.Add(closeRight);
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(CreateTabMenuItem("Duplicate tab", "\uE8C8", () => DuplicateTabAsync(tabId, path)));
        flyout.Items.Add(CreateTabMenuItem("Open in new window", "\uE8A7", () => OpenWindowAsync(tabId, false)));
        var detach = CreateTabMenuItem("Move to new window", "\uE8A7", () => OpenWindowAsync(tabId, true));
        detach.IsEnabled = !pinned;
        flyout.Items.Add(detach);
        flyout.Items.Add(openOther);
        flyout.Items.Add(copyPath);
        flyout.Opening += (_, _) =>
        {
            var tabs = _workspace?.TabStrip(tabId.Pane).Tabs;
            var index = tabs?.FindIndex(tab => tab.Id == tabId.TabId) ?? -1;
            find.KeyboardAcceleratorTextOverride = ShortcutLabelFor("find-tab") ?? "";
            // The same tab can visit many folders over this menu's lifetime.
            path = index >= 0 ? tabs![index].Path : "";
            closeOthers.IsEnabled = tabs?.Any(t => t.Id != tabId.TabId && !t.Pinned) == true;
            closeRight.IsEnabled = index >= 0 && tabs?.Skip(index + 1).Any(t => !t.Pinned) == true;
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

        var others = workspace.TabStrip(tabId.Pane).Tabs
            .Where(tab => tab.Id != tabId.TabId && !tab.Pinned)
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

        var pane = workspace.TabStrip(tabId.Pane);
        var index = pane.Tabs.FindIndex(tab => tab.Id == tabId.TabId);
        if (index < 0 || index >= pane.Tabs.Count - 1)
        {
            return;
        }

        var right = pane.Tabs.Skip(index + 1).Where(tab => !tab.Pinned).Select(tab => tab.Id).ToList();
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

    private Button CreateTabCloseButton(PaneTab tabId)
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
        return close;
    }

    private void UpdateSidebarEmptyStates()
    {
        if (_workspace is null)
        {
            return;
        }

        UpdateTreeStatus(_workspace);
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
        FolderTreeSection.Visibility = SidebarSectionVisibility.FolderTree(settings) ? Visibility.Visible : Visibility.Collapsed;
        BookmarksSection.Visibility = SidebarSectionVisibility.Bookmarks(settings) ? Visibility.Visible : Visibility.Collapsed;
        RecentSection.Visibility = SidebarSectionVisibility.Recent(settings, _workspace.RecentPaths.Count) ? Visibility.Visible : Visibility.Collapsed;
        SidebarPanel.CollectionSection.Visibility = settings.ShowSmartFolders && SidebarPanel.SavedCollections.Items.Count > 0
            ? Visibility.Visible : Visibility.Collapsed;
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
        _pluginSidebar.ApplyPluginSectionCollapse();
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
        _pluginSidebar.ActivateVisiblePluginSections();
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

    private static T? ChromeResource<T>(string key) where T : class
    {
        return Application.Current.Resources.TryGetValue(key, out var value) && value is T resource
            ? resource
            : null;
    }

    internal static Style? ChromeStyle(string key) => ChromeResource<Style>(key);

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
        WindowLayoutController.ResetHiddenListHorizontalScroll(list);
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
            WindowLayoutController.ResetHiddenListHorizontalScroll(list);
            if (FindDescendant<ScrollViewer>(list) is { } scroll)
            {
                scroll.ViewChanged -= OnThumbnailViewportChanged;
                scroll.ViewChanged += OnThumbnailViewportChanged;
            }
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

        var row = path is null ? null
            : list.ItemsSource is VirtualSearchRows search ? search.Find(path)
            : rows.FirstOrDefault(row => PathRules.SameListedPath(row.Path, path));
        if (several)
        {
            // Assigning SelectedItem alone leaves the other selected rows as they are.
            list.SelectedItems.Clear();
        }

        if (!ReferenceEquals(list.SelectedItem, row)) list.SelectedItem = row;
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
        if (replaceSelection && _workspace is { } workspace && list.ItemsSource is VirtualFileRows source
            && list.SelectedItem is FileRow row && source.IndexOf(row) is var index && index >= 0)
        {
            workspace.KeepSelectedRows(pane, IndexRanges.Of((index, 1)));
        }
    }

    private HashSet<string>? _activeSyncCutPaths;

    private FileRow ToFileRow(FileEntry entry) =>
        ToFileRow(entry, _workspace?.Normalize(_workspace.ActivePane) ?? PaneId.Primary);

    private FileRow ToFileRow(FileEntry entry, PaneId pane) => ToFileRow(entry, pane, null);

    private FileRow ToFileRow(FileEntry entry, PaneId pane, FileRow? previous)
    {
        var cut = _activeSyncCutPaths is not null
            ? _activeSyncCutPaths.Contains(entry.Path)
            : (_workspace?.Clipboard is { Operation: ClipboardOperation.Cut, HasItems: true } clipboard
                && clipboard.SourcePaths.Any(path => path == entry.Path));
        entry.Annotation = _workspace?.Annotations.Index.Find(entry.Path);
        entry.Labels = _workspace?.FileTags.GetValueOrDefault(entry.Path);
        var tag = entry.Labels?.FirstOrDefault();

        if (previous is not null && previous.StillRepresents(entry)
            && previous.IsCut == cut && previous.Difference == PaneDifference.None
            && previous.TagColor == (tag?.Color ?? "") && ReferenceEquals(previous.SourceLabels, entry.Labels))
            return previous;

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
        var row = ToFileRow(ResultProjection.Entry(result), pane);
        row.IsResult = true;
        row.Hit = result.Hit;
        return row;
    }

    private async Task RecoverFolderAsync(PaneId id, bool back)
    {
        if (_workspace is not { } workspace || workspace.Normalize(id) != id
            || workspace.Pane(id) is not { OpenProblem: not null, Opening: null } pane) return;
        workspace.ActivatePane(id);
        if (back && pane.ReturnFolder != null) await workspace.GoBackAsync(id);
        else if (!back) await workspace.RefreshAsync(id);
        if (_workspace == workspace && workspace.ActivePane == id && pane.OpenProblem == null)
            MarqueeParts(id).List.Focus(FocusState.Programmatic);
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
        var view = pane.Id == PaneId.Primary ? PrimaryPane : SecondaryPane;
        view.ShowNavigationState(pane, searching);
        var problem = searching ? null : pane.OpenProblem;
        var error = problem?.Message ?? (searching ? null : pane.RefreshError) ?? (_workspace is not null && pane.Id == _workspace.ActivePane ? _workspace.ErrorMessage : null);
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

        title.Text = problem?.Stopped == true ? "Stopped opening this folder" : state.Title;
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
        ReferenceEquals(left, right) || left.Path == right.Path
        && left.Name == right.Name
        && left.IsResult == right.IsResult
        && left.Hit == right.Hit
        && left.IsDir == right.IsDir
        && left.IsSymlink == right.IsSymlink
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
        && left.Difference == right.Difference
        && left.LinkBadge == right.LinkBadge
        && left.IsHidden == right.IsHidden
        && left.PathText == right.PathText
        && left.ParentText == right.ParentText
        && left.TagColor == right.TagColor
        && left.TagName == right.TagName
        && left.Annotation == right.Annotation
        && left.AvailabilityText == right.AvailabilityText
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

