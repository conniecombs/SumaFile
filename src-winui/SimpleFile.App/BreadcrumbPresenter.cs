using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;

namespace SimpleFile.App;

internal readonly record struct PanePath(PaneId Pane, string Path);
internal readonly record struct FolderBranch(PaneId Pane, string Folder, string? Child);
internal readonly record struct BreadcrumbSource(ExplorerPane Pane, PaneId ActivePane, bool ShowHidden, bool NaturalSort);

/// <summary>One window's two breadcrumb trails and its one open folder or parent picker.</summary>
internal sealed class BreadcrumbPresenter
{
    private sealed class Trail(PaneView view)
    {
        internal StackPanel Host { get; } = view.BreadcrumbHost;
        internal ScrollViewer Scroller { get; } = view.BreadcrumbScroller;
        internal BreadcrumbState? State { get; set; }
    }

    private readonly Trail _primary, _secondary;
    private readonly Func<PaneId, BreadcrumbSource?> _source;
    private readonly Func<PaneId, string, BranchTarget, Task> _openFolder;
    private readonly Action<FrameworkElement> _attachDrop;
    private readonly Func<string, Brush> _brush;
    private readonly Style? _style;
    private readonly UiActionRunner _uiActions;
    private bool _closed;

    internal BreadcrumbPresenter(PaneView primary, PaneView secondary, Func<PaneId, BreadcrumbSource?> source,
        Func<PaneId, string, BranchTarget, Task> openFolder, Action<FrameworkElement> attachDrop,
        Func<string, Brush> brush, Style? style, UiActionRunner uiActions)
    {
        _source = source;
        _openFolder = openFolder;
        _attachDrop = attachDrop;
        _brush = brush;
        _style = style;
        _uiActions = uiActions;
        _primary = new(primary);
        _secondary = new(secondary);
        _primary.Scroller.SizeChanged += Resize;
        _secondary.Scroller.SizeChanged += Resize;
    }

    private void Resize(object sender, SizeChangedEventArgs args) =>
        Render(ReferenceEquals(sender, _primary.Scroller) ? PaneId.Primary : PaneId.Secondary);

    internal void RefreshTheme()
    {
        _primary.State = _secondary.State = null;
        Render(PaneId.Primary);
        Render(PaneId.Secondary);
    }

    internal void Close()
    {
        if (_closed) return;
        _closed = true;
        _primary.Scroller.SizeChanged -= Resize;
        _secondary.Scroller.SizeChanged -= Resize;
        Dismiss();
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

    internal void Render(PaneId pane)
    {
        if (_closed) return;
        if (_open is { } pick && !Current(pick)) Dismiss();
        var trail = pane == PaneId.Primary ? _primary : _secondary;
        var host = trail.Host;
        var crumbs = _source(pane)?.Pane.Breadcrumbs ?? [];
        var width = Math.Floor(trail.Scroller.ActualWidth / 4) * 4;
        var lastIndex = crumbs.Count - 1;
        if (lastIndex < 0)
        {
            if (host.Children.Count > 0) host.Children.Clear();
            trail.State = null;
            return;
        }

        var prior = trail.State;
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
                    Foreground = _brush("SfTextMutedBrush"), VerticalAlignment = VerticalAlignment.Center,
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
                    Style = _style,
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
                button = new Button { Content = caption, Style = _style };
                button.Click += OnBreadcrumbClick;
                _attachDrop(button);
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
            button.Foreground = _brush(isLast ? "SfTextPrimaryBrush" : index == 0 ? "SfAccentBrush" : "SfTextMutedBrush");
            Place(button);
            if (!isLast || subfolders) Separator(index);
        }
        while (host.Children.Count > slot)
        {
            if (host.Children[^1] is Button { Flyout: { IsOpen: true } old }) old.Hide();
            host.Children.RemoveAt(host.Children.Count - 1);
        }
        trail.State = new BreadcrumbState(width, crumbs, sizes, layout.FirstTail);
    }

    private Button ParentMenu(IReadOnlyList<BreadcrumbSegment> crumbs, PaneId pane, int firstTail)
    {
        var flyout = new MenuFlyout();
        var more = new Button
        {
            Style = _style, Content = "…", Width = BreadcrumbLayout.MoreWidth,
            Flyout = flyout, HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        flyout.Opening += (_, _) => Track(flyout, more, pane);
        flyout.Closed += (_, _) => Forget(flyout);
        foreach (var hidden in crumbs.Skip(1).Take(firstTail - 1))
        {
            var entry = new MenuFlyoutItem { Text = hidden.Label, Tag = new PanePath(pane, hidden.Path) };
            ToolTipService.SetToolTip(entry, hidden.Path);
            entry.Click += (_, _) => Choose(flyout, hidden.Path, BranchTarget.Same);
            flyout.Items.Add(entry);
        }
        AutomationProperties.SetName(more, $"Show {flyout.Items.Count} parent folders");
        ToolTipService.SetToolTip(more, "Show parent folders");
        return more;
    }

    private async void OnBreadcrumbClick(object sender, RoutedEventArgs args)
    {
        if (!_closed && sender is Button { Tag: PanePath target })
            await _uiActions.RunAsync("Breadcrumb", () => _openFolder(target.Pane, target.Path, BranchTarget.Same));
    }

    private sealed record Selection(FlyoutBase Flyout, Button Anchor, object? Address, PaneId Pane,
        PaneId Active, ExplorerPane Source, FolderVisit? Visit, string? Tab, string Path);

    private Selection? _open;
    internal Flyout? FolderPicker => _open?.Flyout as Flyout;

    private void Track(FlyoutBase flyout, Button anchor, PaneId pane)
    {
        Dismiss();
        if (_closed || _source(pane) is not { } source) return;
        var view = source.Pane;
        _open = new(flyout, anchor, anchor.Tag, pane, source.ActivePane, view, view.Visit, view.ActiveTabId, view.Path);
    }

    // A reused button can represent the same path on a different visit, even on the same tab.
    private bool Current(Selection selection) =>
        !_closed && selection.Anchor.IsLoaded && Equals(selection.Address, selection.Anchor.Tag)
        && _source(selection.Pane) is { } source && source.ActivePane == selection.Active
        && ReferenceEquals(source.Pane, selection.Source) && source.Pane.ActiveTabId == selection.Tab
        && ReferenceEquals(selection.Visit, source.Pane.Visit) && source.Pane.Path == selection.Path;

    private void Forget(FlyoutBase flyout)
    {
        if (_open?.Flyout != flyout) return;
        _open = null;
        if (flyout is Flyout { Content: FolderBranchPicker picker }) picker.End();
    }

    private void Dismiss()
    {
        if (_open is not { } selection) return;
        Forget(selection.Flyout);
        selection.Flyout.Hide();
    }

    private void Choose(FlyoutBase flyout, string path, BranchTarget target)
    {
        if (_open is not { } selection || selection.Flyout != flyout) return;
        Dismiss();
        if (Current(selection))
            _ = _uiActions.RunAsync("Open folder", () => _openFolder(selection.Pane, path, target));
    }

    private void ShowFolderBranch(object sender, RoutedEventArgs args)
    {
        if (_closed || sender is not Button { Tag: FolderBranch address } arrow
            || _source(address.Pane) is not { } source) return;
        var flyout = new Flyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var picker = new FolderBranchPicker(address.Folder, address.Child, source.ShowHidden, source.NaturalSort,
            (path, target) => Choose(flyout, path, target));
        flyout.Content = picker;
        flyout.Opened += (_, _) =>
        {
            if (_open?.Flyout == flyout) picker.Begin();
        };
        flyout.Closed += (_, _) => Forget(flyout);
        Track(flyout, arrow, address.Pane);
        flyout.ShowAt(arrow);
    }
}
