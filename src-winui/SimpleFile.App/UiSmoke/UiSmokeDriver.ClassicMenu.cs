#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    // A button's automation name can be complete even when only one letter fits.
    // Exercise the actual styled buttons, including expansion from the compact row.
    private async Task SmokeClassicMenuAsync(List<object> results, string? captureRoot = null)
    {
        var menu = SmokeDescendants<ClassicMenuView>(_layout.RootGrid).Single();
        var headings = menu.Children.OfType<StackPanel>().Single();
        var compact = menu.Children.OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "Classic.Menu");
        var commands = menu.Children.OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "Classic.Commands");
        var host = (Border)menu.Parent;
        var original = host.Width;
        try
        {
            foreach (var (name, width) in new[] { ("wide", 1280), ("medium", 680), ("narrow", 520), ("restored", 1280) })
            {
                host.Width = width;
                host.UpdateLayout();
                await SmokeWaitAsync(() => Math.Abs(menu.ActualWidth - width) < 1, $"menu width {width}");
                menu.UpdateLayout();
                var collapsed = compact.Visibility == Visibility.Visible;
                SmokeAssert(collapsed == (headings.Visibility == Visibility.Collapsed), "Exactly one menu row must be visible");
                if (width != 680) SmokeAssert(collapsed == (width == 520), $"Unexpected menu at {width}");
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
}
#endif
