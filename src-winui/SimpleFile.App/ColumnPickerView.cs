using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

/// <summary>Build fresh controls for each header or background flyout. A menu item can only have one parent.</summary>
internal static class ColumnPickerView
{
    internal static IEnumerable<MenuFlyoutItemBase> Items(ColumnLayout layout, Func<Task> editRules,
        Action<string> applyPreset, Action<string, bool> setVisible)
    {
        var display = new MenuFlyoutItem { Text = "Columns and highlights…" };
        AutomationProperties.SetAutomationId(display, "Columns.DisplayRules");
        display.Click += async (_, _) => await editRules();
        yield return display;

        var presets = new MenuFlyoutSubItem { Text = "Presets" };
        foreach (var preset in ColumnLayout.Presets.Keys)
        {
            var item = new MenuFlyoutItem { Text = ColumnLayout.PresetLabel(preset) };
            AutomationProperties.SetAutomationId(item, $"Columns.Preset.{preset}");
            item.Click += (_, _) => applyPreset(preset);
            presets.Items.Add(item);
        }
        yield return presets;
        yield return new MenuFlyoutSeparator();

        foreach (var group in ColumnMenuGroup.For(layout))
        {
            if (group.Label is null)
            {
                foreach (var column in group.Columns) yield return Toggle(column);
                yield return new MenuFlyoutSeparator();
                continue;
            }

            var submenu = new MenuFlyoutSubItem { Text = group.Label };
            foreach (var column in group.Columns) submenu.Items.Add(Toggle(column));
            yield return submenu;
        }

        ToggleMenuFlyoutItem Toggle(FileListColumn column)
        {
            var id = column.Id;
            var toggle = new ToggleMenuFlyoutItem { Text = column.Label, IsChecked = layout.IsVisible(id) };
            AutomationProperties.SetAutomationId(toggle, $"Columns.{id}");
            // Header menus are reused. Read the check mark at click time, not the initial visibility.
            toggle.Click += (_, _) => setVisible(id, toggle.IsChecked);
            return toggle;
        }
    }
}
