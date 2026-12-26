using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

internal sealed record ClassicMenuSnapshot(IReadOnlyList<ClassicMenu> Menus, ClassicMenuTarget Target,
    IReadOnlyDictionary<string, int> PluginEpochs)
{
    internal ClassicMenuInvocation Capture(ClassicMenuItem item) =>
        new(item, Target, PluginEpochs.TryGetValue(item.Id, out var epoch) ? epoch : null);

    internal ClassicMenuInvocation? Find(string id, bool pinned) =>
        Menus.SelectMany(m => m.Groups).SelectMany(g => g.Items)
            .FirstOrDefault(i => i.Id == id && i.IsPinned == pinned) is { } item ? Capture(item) : null;
}

// A native MenuFlyout per heading lets keyboard, pointer and automation
// all take the same fresh snapshot in Opening, including at compact widths.
internal sealed class ClassicMenuView : Grid
{
    private readonly Func<ClassicMenuSnapshot?> _capture;
    private readonly Func<MenuFlyoutItem, Task> _invoke;
    private readonly Func<ClassicMenuItem, string> _describe;
    private readonly StackPanel _headings = new() { Orientation = Orientation.Horizontal, Spacing = 1 };
    private readonly Button _compact;
    private readonly Button _commands;
    private readonly TextBlock _caption = new() { Text = "Commands", FontSize = 13 };
    private readonly List<Button> _buttons = [];
    private Button? _open;
    private string[] _shortcuts = [];

    internal ClassicMenuView(Style? style, Func<ClassicMenuSnapshot?> capture, Func<MenuFlyoutItem, Task> invoke,
        Func<ClassicMenuItem, string> describe, Action commands)
    {
        _capture = capture;
        _invoke = invoke;
        _describe = describe;
        Padding = new Thickness(8, 2, 10, 2);
        ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Children.Add(_headings);
        foreach (var title in ClassicMenuChrome.Headings)
        {
            var button = Heading(title, style);
            _buttons.Add(button);
            _headings.Children.Add(button);
        }
        _compact = Heading("Menu", style);
        _compact.Visibility = Visibility.Collapsed;
        Children.Add(_compact);
        _commands = new Button
        {
            Style = style, Padding = new Thickness(10, 0, 10, 0), MinHeight = 32,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7,
                Children = { new FontIcon { Glyph = "\uE756", FontSize = 14 }, _caption } },
        };
        Identify(_commands, "Commands", "Commands");
        _commands.Click += (_, _) => commands();
        SetColumn(_commands, 1);
        Children.Add(_commands);
        SizeChanged += (_, e) =>
        {
            // A collapsed StackPanel reports a width of zero. Measure the
            // buttons for the active text scale even when expanding again.
            foreach (var button in _buttons)
                button.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var needed = Math.Max(560, _buttons.Sum(b => b.DesiredSize.Width) + (_buttons.Count - 1) * _headings.Spacing);
            var compact = e.NewSize.Width < needed + 76;
            _caption.Visibility = e.NewSize.Width < needed + 158 ? Visibility.Collapsed : Visibility.Visible;
            _headings.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            _compact.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        };
    }

    internal void SetKeys(IEnumerable<string> shortcuts, string? commandKeys)
    {
        _shortcuts = shortcuts.ToArray();
        var keys = ClassicMenuChrome.AccessKeys(_shortcuts);
        foreach (var button in _buttons) button.AccessKey = keys[(string)button.Content];
        _compact.AccessKey = keys["File"];
        ToolTipService.SetToolTip(_commands, string.IsNullOrEmpty(commandKeys) ? "Commands" : $"Commands ({commandKeys})");
    }

    private Button Heading(string title, Style? style)
    {
        var flyout = new MenuFlyout();
        var button = new Button
        {
            Content = title, Style = style, MinHeight = 32, FontSize = 14, Padding = new Thickness(10, 0, 10, 0),
            HorizontalAlignment = HorizontalAlignment.Left, Flyout = flyout,
        };
        Identify(button, title, title);
        flyout.Opening += (_, _) =>
        {
            _open = button;
            flyout.Items.Clear();
            if (_capture() is not { } snapshot) return;
            foreach (var menu in snapshot.Menus)
            {
                if (title == menu.Title) Populate(flyout.Items, menu, snapshot);
                else if (title == "Menu")
                {
                    var sub = new MenuFlyoutSubItem { Text = menu.Title };
                    Identify(sub, "Menu." + menu.Title, menu.Title);
                    Populate(sub.Items, menu, snapshot);
                    flyout.Items.Add(sub);
                }
            }
            ApplyItemKeys(flyout.Items, title == "Menu");
        };
        flyout.Closed += (_, _) => { if (_open == button) _open = null; };
        button.PointerEntered += (_, _) =>
        {
            if (_open is not null && _open != button) SwitchTo(button);
        };
        button.PreviewKeyDown += OnArrow;
        return button;
    }

    private void ApplyItemKeys(IList<MenuFlyoutItemBase> items, bool compactHeadings = false)
    {
        var actions = items.Where(item => item is MenuFlyoutItem or MenuFlyoutSubItem).ToArray();
        var labels = actions.Select(item => item is MenuFlyoutItem leaf ? leaf.Text : ((MenuFlyoutSubItem)item).Text).ToArray();
        var keys = compactHeadings
            ? _buttons.Select(button => button.AccessKey).ToArray()
            : ClassicMenuChrome.ItemKeys(labels, _shortcuts);
        for (var i = 0; i < actions.Length; i++)
        {
            actions[i].AccessKey = keys[i];
            if (actions[i] is MenuFlyoutSubItem sub) ApplyItemKeys(sub.Items);
        }
    }

    private void SwitchTo(Button next)
    {
        var wasOpen = _open is not null;
        _open?.Flyout?.Hide();
        next.Focus(FocusState.Keyboard);
        if (wasOpen) next.Flyout.ShowAt(next);
    }

    private void OnArrow(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is not (VirtualKey.Left or VirtualKey.Right) || _headings.Visibility != Visibility.Visible
            || MainWindow.IsKeyDown(VirtualKey.Control) || MainWindow.IsKeyDown(VirtualKey.Shift)
            || MainWindow.IsKeyDown(VirtualKey.Menu) || MainWindow.IsKeyDown(VirtualKey.LeftWindows)
            || MainWindow.IsKeyDown(VirtualKey.RightWindows)) return;
        var index = _buttons.IndexOf(_open ?? sender as Button ?? _compact);
        if (index < 0) return;
        e.Handled = true;
        SwitchTo(_buttons[(index + (e.Key == VirtualKey.Left ? -1 : 1) + _buttons.Count) % _buttons.Count]);
    }

    private void Populate(IList<MenuFlyoutItemBase> items, ClassicMenu menu, ClassicMenuSnapshot snapshot)
    {
        foreach (var group in menu.Groups)
        {
            var nested = group.Title is "Selection rules" or "Folder filters" or "Workflows" or "Pinned"
                or "Icon size" or "Resize" or "Profiles" or "Toolbar" or "Paste as" or "Collections";
            if (nested)
            {
                var sub = new MenuFlyoutSubItem { Text = group.Title };
                Identify(sub, "Group." + group.Title, group.Title);
                foreach (var entry in group.Items) sub.Items.Add(Create(snapshot.Capture(entry)));
                items.Add(sub);
                continue;
            }
            if (items.Count > 0) items.Add(new MenuFlyoutSeparator());
            foreach (var entry in group.Items)
            {
                var item = Create(snapshot.Capture(entry));
                if (_open != _compact) item.PreviewKeyDown += OnArrow;
                items.Add(item);
            }
        }
    }

    internal MenuFlyoutItem Create(ClassicMenuInvocation invocation)
    {
        var entry = invocation.Item;
        var description = _describe(entry);
        MenuFlyoutItem item = entry.Action == ClassicMenuAction.TogglePanel
            ? new ToggleMenuFlyoutItem { IsChecked = entry.IsChecked }
            : new MenuFlyoutItem();
        item.Tag = invocation;
        item.Text = entry.Action == ClassicMenuAction.TogglePanel ? description : entry.Label;
        item.IsEnabled = entry.Enabled;
        item.KeyboardAcceleratorTextOverride = entry.Shortcut ?? "";
        Identify(item, (entry.IsPinned ? "Pin." : "Action.") + entry.Id, description);
        if (!entry.Enabled || description != entry.Label) ToolTipService.SetToolTip(item, description);
        item.Click += (_, _) => _ = _invoke(item);
        return item;
    }

    private static void Identify(FrameworkElement element, string id, string name)
    {
        AutomationProperties.SetAutomationId(element, "Classic." + id);
        AutomationProperties.SetName(element, name);
    }
}
