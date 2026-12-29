using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

// Pilot only. Exercise the actual WinUI items with synthetic selections. Never invoke a file operation.
internal static class ContextMenuProbe
{
    internal static async Task<Dictionary<string, int>> RunAsync(FrameworkElement anchor,
        Action<MenuFlyout, PaneId, ContextMenuRequest> populate, Func<PaneId, string, MenuFlyout> header,
        ColumnLayout layout)
    {
        var rows = new Dictionary<string, int>();
        var menu = new MenuFlyout();
        foreach (var (name, count, folder, expected) in new[]
        {
            ("file", 1, false, 13), ("folder", 1, true, 14), ("several", 3, false, 9), ("background", 0, false, 8),
        })
        {
            populate(menu, PaneId.Primary, new ContextMenuRequest
            {
                SelectionCount = count, SelectedIsDirectory = folder, FolderSelectionCount = folder ? 1 : 0,
                AllSelectedAreFiles = count == 1 && !folder, WindowsMenuAvailable = true,
            });
            Count(name, menu, expected);
            if (count == 0)
            {
                var columns = Group(menu, "Columns");
                Require(menu.Items[menu.Items.IndexOf(columns) - 1].Name == "ctx-refresh", "Columns placement");
                CheckColumns(columns.Items, layout);
                await ExpandAsync(anchor, menu, columns, GroupItem(columns.Items, "File details"));
                continue;
            }

            var more = Group(menu, "More actions");
            Require(more.Items[^2] is MenuFlyoutSeparator && more.Items[^1] is MenuFlyoutItem
                { Name: "ctx-delete-permanent", KeyboardAcceleratorTextOverride: "Shift+Delete" }, "Permanent deletion");
            var clipboard = Group(menu, "Clipboard");
            await ExpandAsync(anchor, menu, clipboard, clipboard.Items.Single(item => item.Name == "ctx-copy-path"));
        }

        populate(menu, PaneId.Primary, ContextMenuLayout.Sample(ContextMenuLayout.File, [
            new("mix", "Inspect", [new("plugin:mix:summary", "Summarize file types", "")]),
            new("tags", "Inspect", [
                new("plugin:tags:suggest", "Suggest image labels", ""),
                new("plugin:tags:apply", "Auto-tag selected images", ""),
            ]),
            new("text", "Inspect", [new("plugin:text:format", "Inspect text format", "singleFile")]),
        ]));
        var inspect = Group(menu, "Inspect");
        Require(inspect.Items.Select(item => (item.Tag as ContextMenuEntry)?.Id).SequenceEqual(
            ["plugin:mix:summary", "plugin:tags:suggest", "plugin:tags:apply", "plugin:text:format"]), "Inspect commands");
        await ExpandAsync(anchor, menu, inspect, inspect.Items[^1]);

        var regular = header(PaneId.Primary, "date");
        Count("header", regular, 11);
        CheckColumns(regular.Items, layout);
        var move = Group(regular, "Move column");
        await ExpandAsync(anchor, regular, move, move.Items[0]);
        Require(move.Items[0].IsEnabled == layout.CanMove("date", -1) &&
            move.Items[1].IsEnabled == layout.CanMove("date", 1), "Move availability");
        var details = Group(regular, "File details");
        await ExpandAsync(anchor, regular, details, details.Items.OfType<ToggleMenuFlyoutItem>().First());
        var fit = Group(regular, "Size to fit");
        await ExpandAsync(anchor, regular, fit, fit.Items[1]);
        var lazy = header(PaneId.Primary, "size");
        Require(lazy.Items.OfType<ToggleMenuFlyoutItem>().Any(i => i.Text == "Read as rows appear"), "Lazy column");
        return rows;

        void Count(string name, MenuFlyout flyout, int expected)
        {
            rows[name] = flyout.Items.Count(item => item is not MenuFlyoutSeparator);
            Require(rows[name] == expected, $"{name} has {rows[name]} rows, expected {expected}");
        }
    }

    private static MenuFlyoutSubItem Group(MenuFlyout menu, string text) => GroupItem(menu.Items, text);

    private static MenuFlyoutSubItem GroupItem(IList<MenuFlyoutItemBase> items, string text) =>
        items.OfType<MenuFlyoutSubItem>().Single(item => item.Text == text);

    private static void CheckColumns(IList<MenuFlyoutItemBase> items, ColumnLayout layout)
    {
        var toggles = items.Concat(items.OfType<MenuFlyoutSubItem>().SelectMany(group => group.Items))
            .OfType<ToggleMenuFlyoutItem>().ToArray();
        Require(toggles.Length == layout.Columns.Count - 1, "Column count");
        foreach (var column in layout.Columns.Where(c => c.Id != "name"))
        {
            var toggle = toggles.Single(item => AutomationProperties.GetAutomationId(item) == "Columns." + column.Id);
            Require(toggle.Text == column.Label && toggle.IsChecked == layout.IsVisible(column.Id), column.Label);
        }
        Require(GroupItem(items, "Presets").Items.Count == ColumnLayout.Presets.Count, "Column presets");
    }

    private static async Task ExpandAsync(FrameworkElement anchor, MenuFlyout menu, MenuFlyoutSubItem group,
        MenuFlyoutItemBase target)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Closed(object? sender, object args) => closed.TrySetResult();
        menu.Closed += Closed;
        try
        {
            menu.ShowAt(anchor);
            for (var i = 0; i < 100 && !group.IsLoaded; i++) await Task.Delay(20);
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(group);
            if (peer?.GetPattern(PatternInterface.ExpandCollapse) is not IExpandCollapseProvider expand)
                throw new InvalidOperationException($"Cannot expand {group.Text}.");
            expand.Expand();
            for (var i = 0; i < 100 && !target.IsLoaded; i++) await Task.Delay(20);
            Require(menu.IsOpen && target.IsLoaded && target.Focus(FocusState.Keyboard), $"Focus inside {group.Text}");
            menu.Hide();
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            menu.Closed -= Closed;
            if (menu.IsOpen) menu.Hide();
        }
    }

    private static void Require(bool passed, string check)
    {
        if (!passed) throw new InvalidOperationException($"Context menu check failed. {check}.");
    }
}
