#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private ClassicMenuView SmokeMenu() => SmokeDescendants<ClassicMenuView>(_layout.RootGrid).Single();

    private static async Task<bool> SmokeSetMenuWidthAsync(ClassicMenuView menu, int width)
    {
        var host = (Border)menu.Parent;
        host.Width = width;
        host.UpdateLayout();
        await SmokeWaitAsync(() => Math.Abs(menu.ActualWidth - width) < 1, $"menu width {width}");
        menu.UpdateLayout();
        var collapsed = SmokeCompactMenu(menu).Visibility == Visibility.Visible;
        var headings = menu.Children.OfType<StackPanel>().Single();
        SmokeAssert(collapsed == (headings.Visibility == Visibility.Collapsed), "Exactly one menu row must be visible");
        if (width != 680) SmokeAssert(collapsed == (width == 520), $"Unexpected menu at {width}");
        return collapsed;
    }

    private static Button SmokeCompactMenu(ClassicMenuView menu) =>
        menu.Children.OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "Classic.Menu");

    // A button's automation name can be complete even when only one letter fits.
    // Exercise the actual styled buttons, including expansion from the compact row.
    private async Task SmokeClassicMenuAsync(List<object> results, string? captureRoot = null)
    {
        var menu = SmokeMenu();
        var headings = menu.Children.OfType<StackPanel>().Single();
        var compact = SmokeCompactMenu(menu);
        var commands = menu.Children.OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "Classic.Commands");
        var host = (Border)menu.Parent;
        var original = host.Width;
        try
        {
            foreach (var (name, width) in new[] { ("wide", 1280), ("medium", 680), ("narrow", 520), ("restored", 1280) })
            {
                var collapsed = await SmokeSetMenuWidthAsync(menu, width);
                Button[] buttons = collapsed ? [compact] : headings.Children.OfType<Button>().ToArray();
                SmokeAssert(buttons.Select(b => b.Content).SequenceEqual(collapsed ? ["Menu"] : ClassicMenuChrome.Headings),
                    "Missing or reordered headings");
                foreach (var button in buttons)
                {
                    SmokeAssert(SmokeButtonText(button) is { } text && text.TextWidth <= text.Room + 1,
                        $"Menu heading {button.Content} clipped at {width} (button width {button.ActualWidth})");
                }
                var content = (StackPanel)commands.Content;
                var caption = content.Children.OfType<TextBlock>().Single();
                var labeled = caption.Visibility == Visibility.Visible;
                var required = content.Children.OfType<FontIcon>().Single().ActualWidth +
                    (labeled ? content.Spacing + caption.ActualWidth : 0);
                SmokeAssert(required > 0 && commands.ActualWidth + 1 >= required + commands.Padding.Left + commands.Padding.Right
                    && (!labeled || !caption.IsTextTrimmed) && (width != 1280 || labeled), $"Commands clipped at {width}");
                var last = buttons[^1];
                SmokeAssert(last.TransformToVisual(commands).TransformPoint(default).X + last.ActualWidth <= 1,
                    $"Headings overlap Commands at {width}");
                if (captureRoot is not null) await SmokeCaptureAsync(host, Path.Combine(captureRoot, $"menu-{name}.png"));
                results.Add(new { scenario = "classic-menu", name, width, collapsed, labeled, widths = buttons.Select(b => b.ActualWidth).ToArray() });
            }
        }
        finally { host.Width = original; }
    }

    // Exercise the native Plugins > Pinned path after plugin reload. A detached
    // MenuFlyoutItem cannot prove that an assistive technology can reach or
    // toggle the panel in the attached popup.
    private static async Task SmokeInvokePanelPinAsync(ClassicMenuView view, string command, bool shown)
    {
        static Task WaitAsync(Func<bool> condition, string message) =>
            SmokeWaitWithinAsync(() => Task.FromResult(condition()), TimeSpan.FromSeconds(8), () => message);

        static async Task<IList<MenuFlyoutItemBase>> ExpandAsync(IList<MenuFlyoutItemBase> items, string id)
        {
            var group = items.OfType<MenuFlyoutSubItem>().Single(item => AutomationProperties.GetAutomationId(item) == id);
            await WaitAsync(() => group.IsLoaded, $"Load {id}");
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(group);
            if (peer?.GetPattern(PatternInterface.ExpandCollapse) is not IExpandCollapseProvider expand)
                throw new InvalidOperationException($"Missing ExpandCollapse for {id}.");
            expand.Expand();
            await WaitAsync(() => group.Items.Any(item => item.IsLoaded), $"Expand {id}");
            return group.Items;
        }

        var compact = SmokeCompactMenu(view);
        var collapsed = compact.Visibility == Visibility.Visible;
        var owner = collapsed ? compact : view.Children.OfType<StackPanel>().Single().Children.OfType<Button>()
            .Single(b => AutomationProperties.GetAutomationId(b) == "Classic.Plugins");
        var menu = (MenuFlyout)owner.Flyout;
        try
        {
            menu.ShowAt(owner);
            await WaitAsync(() => menu.IsOpen && menu.Items.Count != 0, "Open Plugins");
            var plugins = collapsed ? await ExpandAsync(menu.Items, "Classic.Menu.Plugins") : menu.Items;
            var pins = await ExpandAsync(plugins, "Classic.Group.Pinned");
            var pin = pins.OfType<ToggleMenuFlyoutItem>()
                .Single(item => AutomationProperties.GetAutomationId(item) == "Classic.Pin." + command);
            await WaitAsync(() => pin.IsLoaded, "Load Hello pin");
            var peer = FrameworkElementAutomationPeer.CreatePeerForElement(pin);
            if (peer?.GetPattern(PatternInterface.Toggle) is not IToggleProvider toggle)
                throw new InvalidOperationException("Missing Toggle provider for the Hello pin.");
            SmokeAssert(peer.IsEnabled() && pin.IsChecked == shown
                && toggle.ToggleState == (shown ? ToggleState.On : ToggleState.Off), "Incorrect native pin state");
            toggle.Toggle();
            await WaitAsync(() => !menu.IsOpen && pin.Tag is null, "Retire the invoked Plugins menu");
        }
        finally { menu.Hide(); }
    }
}
#endif
