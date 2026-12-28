using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace SimpleFile.App;

// Drive the same navigation method as the routed key handler. Use real
// flyouts and XAML focus in the offscreen window without injecting input.
internal static class MenuKeyboardProbe
{
    internal static async Task CheckHeadingsAsync(ClassicMenuView view, Button[] buttons)
    {
        var edit = buttons.Single(button => (string)button.Content == "Edit");
        var options = buttons.Single(button => (string)button.Content == "View");
        var editing = (MenuFlyout)edit.Flyout;
        var viewing = (MenuFlyout)options.Flyout;
        try
        {
            Expect(buttons[0].Focus(FocusState.Keyboard), "Focus File");
            Expect(view.Navigate(buttons[0], VirtualKey.Left), "Wrap to Help");
            Expect(Focused(buttons[^1]) && !buttons[^1].Flyout.IsOpen, "Help heading");
            Expect(view.Navigate(buttons[^1], VirtualKey.Right) && Focused(buttons[0]), "Wrap to File");

            Expect(edit.Focus(FocusState.Keyboard), "Focus Edit");
            Expect(view.Navigate(edit, VirtualKey.Up), "Open Edit from below");
            await WaitForAsync(() => editing.IsOpen && editing.Items.LastOrDefault() is MenuFlyoutItem last
                && AutomationProperties.GetAutomationId(last) == "Classic.Action.settings" && Focused(last), "Edit settings");
            var settings = (MenuFlyoutItem)editing.Items[^1];
            Expect(!view.Navigate(settings, VirtualKey.Down), "Native item navigation");
            Expect(view.Navigate(settings, VirtualKey.Right), "Switch to View");
            await WaitForAsync(() => !editing.IsOpen && settings.Tag is null && viewing.IsOpen
                && viewing.Items.FirstOrDefault() is MenuFlyoutItem first && Focused(first), "View options");
            Expect(!view.Navigate(settings, VirtualKey.Left), "Ignore retired command");
            var submenu = viewing.Items.OfType<MenuFlyoutSubItem>().First();
            Expect(submenu.Focus(FocusState.Keyboard), "Focus a submenu");
            Expect(!view.Navigate(submenu, VirtualKey.Right), "Leave Right to the native submenu");
            Expect(view.Navigate(submenu, VirtualKey.Left), "Return from a top-level group");
            await WaitForAsync(() => !viewing.IsOpen && editing.IsOpen && editing.Items.Any(Focused),
                "Return to Edit");
            Expect(Focused(editing.Items.First(item => item.IsEnabled && item is not MenuFlyoutSeparator)),
                "Skip disabled Edit commands");
            editing.Hide();
            await WaitForAsync(() => !editing.IsOpen && editing.Items.Count == 0, "Release Edit");
        }
        finally
        {
            viewing.Hide();
            editing.Hide();
        }
    }

    internal static async Task CheckCompactAsync(ClassicMenuView view, Button compact, Button hidden)
    {
        var menu = (MenuFlyout)compact.Flyout;
        try
        {
            Expect(!view.Navigate(hidden, VirtualKey.Down), "Reject a hidden heading");
            Expect(compact.Focus(FocusState.Keyboard) && view.Navigate(compact, VirtualKey.Down), "Open compact menu");
            await WaitForAsync(() => menu.IsOpen && menu.Items.FirstOrDefault() is MenuFlyoutSubItem first
                && first.Text == "File" && Focused(first), "Focus compact File");
            Expect(!view.Navigate(menu.Items[0], VirtualKey.Left), "Keep compact arrow navigation native");
            menu.Hide();
            await WaitForAsync(() => !menu.IsOpen && menu.Items.Count == 0, "Release compact menu");
        }
        finally { menu.Hide(); }
    }

    private static bool Focused(Control control) =>
        control.XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), control);

    private static void Expect(bool ok, string operation)
    {
        if (!ok) throw new InvalidOperationException($"Menu keyboard check failed. {operation}.");
    }

    private static async Task WaitForAsync(Func<bool> ready, string operation)
    {
        for (var i = 0; i < 150 && !ready(); ++i) await Task.Delay(20);
        Expect(ready(), operation);
    }
}
