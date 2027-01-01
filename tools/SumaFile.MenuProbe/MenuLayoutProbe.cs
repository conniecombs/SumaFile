using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace SimpleFile.App;

// Exercise real styled controls inside the pilot window. Changing font sizes
// on this strip does not change the user's display or accessibility settings.
internal static class MenuLayoutProbe
{
    internal sealed record Layout(int Width, double TextScale, bool Compact, bool Caption, double Gap);

    // Record the real rows in the empty workspace, then compare both themes and the compact menu.
    internal static void CheckRows(Dictionary<string, string[]> rows, string heading, IList<MenuFlyoutItemBase> items)
    {
        var ids = new List<string>();
        var divider = true;
        foreach (var item in items)
        {
            if (item is MenuFlyoutSeparator)
            {
                if (divider) throw new IOException($"Unexpected separator in {heading}.");
                divider = true;
                continue;
            }
            divider = false;
            if (item is MenuFlyoutSubItem group && (group.Items.Count == 0 || group.Items.Any(i => i is MenuFlyoutSubItem)))
                throw new IOException($"Empty or deeply nested group in {heading}.");
            ids.Add(AutomationProperties.GetAutomationId(item));
        }
        if (divider || ids.Count > 11)
            throw new IOException($"Unexpected first-level rows in {heading}.");
        if (!rows.TryAdd(heading, [.. ids]) && !rows[heading].SequenceEqual(ids))
            throw new IOException($"The order of {heading} changed between presentations.");
    }

    internal static async Task<Layout[]> RunAsync(ClassicMenuView view, Button viewOptions, Button profiles)
    {
        var host = (Border)view.Parent;
        var headings = view.Children.OfType<StackPanel>().Single();
        var buttons = headings.Children.OfType<Button>().ToArray();
        var compact = Command("Classic.Menu");
        var commands = Command("Classic.Commands");
        var content = (StackPanel)commands.Content;
        var caption = content.Children.OfType<TextBlock>().Single();
        var width = host.Width;
        var height = host.Height;
        var labels = buttons.Append(compact).Select(button => (button, size: button.FontSize)).ToArray();
        var captionSize = caption.FontSize;
        var results = new List<Layout>();
        try
        {
            // Keep both dimensions fixed while enlarging and restoring the
            // text. A SizeChanged handler alone cannot cover this transition.
            foreach (var (target, scale) in new[]
            {
                (680, 1d), (680, 1.25), (680, 1.5), (680, 2d), (680, 1d),
                (520, 2d), (914, 2d), (930, 2d), (934, 2d), (940, 2d), (930, 2d), (914, 2d),
                (1280, 2d), (1280, 1d), (520, 2d), (1280, 1d),
            })
            {
                host.Height = target == 680 ? 72 : height;
                host.Width = target;
                foreach (var (label, size) in labels) label.FontSize = size * scale;
                caption.FontSize = captionSize * scale;
                host.UpdateLayout();
                await Task.Delay(80);
                host.UpdateLayout();
                var collapsed = compact.Visibility == Visibility.Visible;
                var labeled = caption.Visibility == Visibility.Visible;
                if (Math.Abs(view.ActualWidth - target) > 1 || collapsed == (headings.Visibility == Visibility.Visible))
                    throw new InvalidOperationException($"Invalid menu strip at {target} and {scale}x.");
                Button[] shown = collapsed ? [compact] : buttons;
                foreach (var button in shown) CheckLabel(button);
                var last = shown[^1];
                var gap = -(last.TransformToVisual(commands).TransformPoint(default).X + last.ActualWidth);
                var icon = content.Children.OfType<FontIcon>().Single();
                var required = icon.ActualWidth + (labeled ? content.Spacing + caption.ActualWidth : 0);
                if (gap < -1 || icon.ActualWidth <= 0 || Room(commands) + 1 < required ||
                    labeled && (caption.IsTextTrimmed || caption.ActualWidth <= 0))
                    throw new InvalidOperationException($"Commands overlap at {target} and {scale}x, gap {gap}.");
                results.Add(new(target, scale, collapsed, labeled, gap));
            }
            var viewing = buttons.Single(button => (string)button.Content == "View");
            await CheckFlyoutAsync(viewing, viewOptions, "view-options");
            await CheckFlyoutAsync(viewing, profiles, "profiles", "Classic.Group.Profiles");
            await MenuKeyboardProbe.CheckHeadingsAsync(view, buttons);
            await CheckResizeAsync(buttons[0], 520, compact);
            await MenuKeyboardProbe.CheckCompactAsync(view, compact, buttons[0]);
            await CheckFlyoutAsync(compact, profiles, "profiles", "Classic.Menu.View", "Classic.Group.Profiles");
            await CheckResizeAsync(compact, 1280, buttons[0]);
            // File is the fallback heading. Resize with focus inside the
            // Edit popup to catch a lost return target.
            var edit = buttons.Single(button => (string)button.Content == "Edit");
            await CheckResizeAsync(edit, 520, compact, focusItem: true);
            await CheckResizeAsync(compact, 1280, edit, focusItem: true);
            var transfer = buttons.Single(button => (string)button.Content == "Transfer");
            await CheckFocusAsync(transfer, 520, compact);
            await CheckFocusAsync(compact, 1280, transfer);
            await CheckFocusAsync(commands, 520, commands);
            await CheckFocusAsync(commands, 1280, commands);
            return results.ToArray();
        }
        finally
        {
            foreach (var (label, size) in labels) label.FontSize = size;
            caption.FontSize = captionSize;
            host.Width = width;
            host.Height = height;
            host.UpdateLayout();
        }

        Button Command(string id) => view.Children.OfType<Button>()
            .Single(button => AutomationProperties.GetAutomationId(button) == id);

        async Task CheckFocusAsync(Button before, int target, Button after)
        {
            if (!before.Focus(FocusState.Keyboard) || !ReferenceEquals(FocusManager.GetFocusedElement(view.XamlRoot), before))
                throw new InvalidOperationException($"Cannot focus {AutomationProperties.GetAutomationId(before)}.");
            host.Width = target;
            host.UpdateLayout();
            await Task.Delay(100);
            var focused = FocusManager.GetFocusedElement(view.XamlRoot);
            if (!ReferenceEquals(focused, after))
                throw new InvalidOperationException($"Expected focus on {AutomationProperties.GetAutomationId(after)} " +
                    $"at {target}, found {(focused is DependencyObject d ? AutomationProperties.GetAutomationId(d) : "none")}.");
        }

        async Task CheckResizeAsync(Button owner, int target, Button replacement, bool focusItem = false)
        {
            var menu = (MenuFlyout)owner.Flyout;
            if (!owner.Focus(FocusState.Keyboard))
                throw new InvalidOperationException("Could not focus the menu anchor.");
            menu.ShowAt(owner);
            await Task.Delay(180);
            if (!menu.IsOpen) throw new InvalidOperationException("Could not open resize probe menu.");
            if (focusItem)
            {
                var item = menu.Items.First(item => item is (MenuFlyoutItem or MenuFlyoutSubItem) && item.IsEnabled);
                if (!item.Focus(FocusState.Keyboard) || !ReferenceEquals(FocusManager.GetFocusedElement(view.XamlRoot), item))
                    throw new InvalidOperationException($"Cannot focus a command in {owner.Content}.");
            }
            host.Width = target;
            host.UpdateLayout();
            for (var i = 0; i < 100 && menu.IsOpen; ++i) await Task.Delay(10);
            var ownerVisible = (owner == compact ? compact.Visibility : headings.Visibility) == Visibility.Visible;
            if (menu.IsOpen || ownerVisible)
                throw new InvalidOperationException($"A hidden {owner.Content} heading retained its menu at {target}.");
            await Task.Delay(100);
            CheckClosed(menu);
            if (!ReferenceEquals(FocusManager.GetFocusedElement(view.XamlRoot), replacement))
                throw new InvalidOperationException($"Closing {owner.Content} did not focus {replacement.Content} at {target}.");
        }
    }

    // Invoke the attached item through WinUI, including the nested route from a narrow window.
    private static async Task CheckFlyoutAsync(Button owner, Button options, string command, params string[] path)
    {
        var menu = (MenuFlyout)owner.Flyout;
        if (options.Flyout.IsOpen) throw new InvalidOperationException($"{command} already open.");
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hidden = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void MenuOpened(object? sender, object args) => opened.TrySetResult();
        void MenuClosed(object? sender, object args) => closed.TrySetResult();
        void OptionsShown(object? sender, object args) => shown.TrySetResult();
        void OptionsClosed(object? sender, object args) => hidden.TrySetResult();
        menu.Opened += MenuOpened;
        menu.Closed += MenuClosed;
        options.Flyout.Opened += OptionsShown;
        options.Flyout.Closed += OptionsClosed;
        try
        {
            menu.ShowAt(owner);
            await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var items = menu.Items;
            foreach (var id in path)
            {
                var group = items.OfType<MenuFlyoutSubItem>().Single(g => AutomationProperties.GetAutomationId(g) == id);
                var groupPeer = FrameworkElementAutomationPeer.CreatePeerForElement(group);
                if (groupPeer?.GetPattern(PatternInterface.ExpandCollapse) is not IExpandCollapseProvider expand)
                    throw new InvalidOperationException($"Cannot expand {id}.");
                expand.Expand();
                items = group.Items;
                for (var i = 0; i < 150 && !items.Any(child => child.IsLoaded); ++i) await Task.Delay(20);
            }
            var item = items.OfType<MenuFlyoutItem>()
                .Single(item => AutomationProperties.GetAutomationId(item) == "Classic.Action." + command);
            var peer = new MenuFlyoutItemAutomationPeer(item);
            if (!menu.IsOpen || !item.IsLoaded || !peer.IsEnabled() || peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
                throw new InvalidOperationException($"{command} is inaccessible.");
            invoke.Invoke();
            await Task.WhenAll(closed.Task, shown.Task).WaitAsync(TimeSpan.FromSeconds(5));
            if (!options.Flyout.IsOpen || menu.IsOpen)
                throw new InvalidOperationException($"{command} did not replace the open menu.");
            CheckClosed(menu);
            if (item.Tag is not null) throw new InvalidOperationException("Retired menu peer retained its target.");

            // Hide returns before the popup finishes closing. Opening another
            // heading during that transition can dismiss the new menu as well.
            options.Flyout.Hide();
            await hidden.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            menu.Opened -= MenuOpened;
            menu.Closed -= MenuClosed;
            options.Flyout.Opened -= OptionsShown;
            options.Flyout.Closed -= OptionsClosed;
            if (options.Flyout.IsOpen) options.Flyout.Hide();
            menu.Hide();
        }
    }

    internal static void CheckClosed(MenuFlyout menu)
    {
        if (menu.IsOpen || menu.Items.Count != 0)
            throw new InvalidOperationException("Closed menu retained its command snapshot.");
    }

    private static double Room(Button button) => button.ActualWidth - button.Padding.Left - button.Padding.Right
        - button.BorderThickness.Left - button.BorderThickness.Right;

    private static void CheckLabel(Button button)
    {
        var probe = new TextBlock
        {
            Text = (string)button.Content,
            FontSize = button.FontSize,
            FontFamily = button.FontFamily,
            FontWeight = button.FontWeight,
            FontStyle = button.FontStyle,
        };
        probe.Measure(new global::Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var height = button.ActualHeight - button.Padding.Top - button.Padding.Bottom
            - button.BorderThickness.Top - button.BorderThickness.Bottom;
        if (Room(button) + 1 < probe.DesiredSize.Width || height + 1 < probe.DesiredSize.Height)
            throw new InvalidOperationException($"Clipped heading {probe.Text} at {probe.FontSize}.");
    }
}
