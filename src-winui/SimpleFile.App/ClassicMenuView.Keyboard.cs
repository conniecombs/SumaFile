using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace SimpleFile.App;

internal sealed partial class ClassicMenuView
{
    private (Button Owner, VirtualKey Edge)? _entry;

    private void OnArrow(object sender, KeyRoutedEventArgs e)
    {
        if (e.Handled || e.Key is not (VirtualKey.Left or VirtualKey.Right or VirtualKey.Up or VirtualKey.Down)
            || MainWindow.IsKeyDown(VirtualKey.Control) || MainWindow.IsKeyDown(VirtualKey.Shift)
            || MainWindow.IsKeyDown(VirtualKey.Menu) || MainWindow.IsKeyDown(VirtualKey.LeftWindows)
            || MainWindow.IsKeyDown(VirtualKey.RightWindows)) return;
        e.Handled = Navigate((Control)sender, e.Key);
    }

    // Leave Enter, Escape, mnemonics and movement inside a submenu to WinUI.
    // Only a visible heading or an item in the current top-level menu can
    // move between headings. A closing popup can still receive input.
    internal bool Navigate(Control origin, VirtualKey key)
    {
        var compact = _compact.Visibility == Visibility.Visible;
        if (origin is Button heading)
        {
            if (compact ? heading != _compact : !_buttons.Contains(heading)) return false;
            if (_open is not null && _open != heading) return false;
            if (key is VirtualKey.Up or VirtualKey.Down)
            {
                if (_open is not null) return false;
                ShowFromKeyboard(heading, key);
                return true;
            }
        }
        else if (origin is not MenuFlyoutItemBase item || _open?.Flyout is not MenuFlyout menu
            || !menu.IsOpen || !menu.Items.Contains(item)
            || item is MenuFlyoutSubItem && (key == VirtualKey.Right
                || !ReferenceEquals(FocusManager.GetFocusedElement(XamlRoot), item)))
            return false;

        if (compact || key is not (VirtualKey.Left or VirtualKey.Right)) return false;
        var owner = _open ?? origin as Button;
        if (owner is null) return false;
        var index = _buttons.IndexOf(owner);
        if (index < 0) return false;
        int offset = key == VirtualKey.Left ? -1 : 1;
        SwitchTo(_buttons[(index + offset + _buttons.Count) % _buttons.Count], keyboard: true);
        return true;
    }

    private void SwitchTo(Button next, bool keyboard = false)
    {
        var previous = _open;
        previous?.Flyout.Hide();
        next.Focus(FocusState.Keyboard);
        if (previous is null) return;
        if (keyboard) ShowFromKeyboard(next, VirtualKey.Down);
        else next.Flyout.ShowAt(next);
    }

    private void ShowFromKeyboard(Button heading, VirtualKey edge)
    {
        _entry = (heading, edge);
        heading.Flyout.ShowAt(heading);
    }

    private void FocusEntry(Button heading, MenuFlyout menu)
    {
        if (_entry is not { } entry || entry.Owner != heading) return;
        _entry = null;
        if (_open != heading || !menu.IsOpen) return;
        var enabled = menu.Items.Where(item => item is (MenuFlyoutItem or MenuFlyoutSubItem) && item.IsEnabled);
        var target = entry.Edge == VirtualKey.Up ? enabled.LastOrDefault() : enabled.FirstOrDefault();
        target?.Focus(FocusState.Keyboard);
    }
}
