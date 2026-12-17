using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

/// <summary>One line of the Context menus page's list, drawn from the editor's row.</summary>
public sealed class ContextMenuRowView
{
    public ContextMenuRowView(ContextMenuEditorRow row)
    {
        Label = row.Label;
        Detail = row.Detail;
        IconGlyph = row.IconGlyph;
        IndentMargin = new Thickness(row.Indent, 0, 0, 0);
    }

    public string Label { get; }
    public string Detail { get; }
    public string IconGlyph { get; }
    public Thickness IndentMargin { get; }
}

/// <summary>
/// The Context menus page. What it does is in <see cref="ContextMenuEditor"/> (ContextMenuEditorTests); this part
/// only shows the editor's rows and passes the buttons and keys on to it.
/// </summary>
public sealed partial class SettingsWindow
{
    private readonly ObservableCollection<ContextMenuRowView> _contextMenuRows = [];
    private ContextMenuEditor _contextMenuEditor = new(CommandSurfaceLayout.CreateDefault());
    private bool _contextMenuPickerLoading;

    /// <summary>The plugins' menu groups, so the page can place them. Set before the settings are loaded.</summary>
    public IReadOnlyList<PluginContextMenuGroup> PluginContextMenus { get; set; } = [];

    private void InitializeContextMenuEditor()
    {
        ContextMenuLayoutList.ItemsSource = _contextMenuRows;
        ApplyContextMenuLayout(CommandSurfaceLayout.CreateDefault());
    }

    private void ApplyContextMenuLayout(CommandSurfaceLayout layout)
    {
        var menu = _contextMenuEditor.Menu;
        _contextMenuEditor = new ContextMenuEditor(layout, PluginContextMenus);
        _contextMenuEditor.SelectMenu(menu);
        _contextMenuPickerLoading = true;
        try
        {
            SelectByTag(ContextMenuPickerComboBox, _contextMenuEditor.Menu);
        }
        finally
        {
            _contextMenuPickerLoading = false;
        }

        ShowContextMenuRows(0);
    }

    /// <summary>Draws the editor's rows again and selects one of them.</summary>
    private void ShowContextMenuRows(int select)
    {
        _contextMenuRows.Clear();
        foreach (var row in _contextMenuEditor.Rows)
        {
            _contextMenuRows.Add(new ContextMenuRowView(row));
        }

        if (_contextMenuRows.Count > 0)
        {
            ContextMenuLayoutList.SelectedIndex = Math.Clamp(select, 0, _contextMenuRows.Count - 1);
        }

        var choices = _contextMenuEditor.Choices();
        ContextMenuAvailableComboBox.ItemsSource = choices;
        ContextMenuAvailableComboBox.SelectedIndex = choices.Count > 0 ? 0 : -1;
        ContextMenuAddCommandButton.IsEnabled = choices.Count > 0;
        ContextMenuPreviewCaption.Text = _contextMenuEditor.PreviewCaption;
        ContextMenuPreviewText.Text = string.Join("\n", _contextMenuEditor.Preview());
        ContextMenuDefaultNote.Visibility = _contextMenuEditor.IsDefault ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Shows the rows after an operation; one that changed nothing (-1) leaves the list as it is.</summary>
    private void AfterContextMenuEdit(int row)
    {
        if (row >= 0)
        {
            ShowContextMenuRows(row);
        }
    }

    private int ContextMenuRowOf(object sender) =>
        sender is Button { Tag: ContextMenuRowView row } ? _contextMenuRows.IndexOf(row) : -1;

    private void OnContextMenuPickerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_contextMenuPickerLoading || ContextMenuPickerComboBox.SelectedItem is not ComboBoxItem { Tag: string menu })
        {
            return;
        }

        _contextMenuEditor.SelectMenu(menu);
        ShowContextMenuRows(0);
    }

    private void OnContextMenuMoveUpClicked(object sender, RoutedEventArgs e) =>
        AfterContextMenuEdit(_contextMenuEditor.MoveUp(ContextMenuRowOf(sender)));

    private void OnContextMenuMoveDownClicked(object sender, RoutedEventArgs e) =>
        AfterContextMenuEdit(_contextMenuEditor.MoveDown(ContextMenuRowOf(sender)));

    private void OnContextMenuMoveInClicked(object sender, RoutedEventArgs e) =>
        AfterContextMenuEdit(_contextMenuEditor.MoveIntoSubmenuAbove(ContextMenuRowOf(sender)));

    private void OnContextMenuMoveOutClicked(object sender, RoutedEventArgs e) =>
        AfterContextMenuEdit(_contextMenuEditor.MoveOutOfSubmenu(ContextMenuRowOf(sender)));

    private void OnContextMenuRemoveClicked(object sender, RoutedEventArgs e)
    {
        var row = ContextMenuRowOf(sender);
        if (row >= 0)
        {
            ShowContextMenuRows(_contextMenuEditor.Remove(row));
        }
    }

    private void OnContextMenuAddCommandClicked(object sender, RoutedEventArgs e)
    {
        if (ContextMenuAvailableComboBox.SelectedItem is ContextMenuChoice choice)
        {
            AfterContextMenuEdit(_contextMenuEditor.Add(ContextMenuLayoutList.SelectedIndex, choice));
        }
    }

    private void OnContextMenuAddSeparatorClicked(object sender, RoutedEventArgs e) =>
        AfterContextMenuEdit(_contextMenuEditor.AddSeparator(ContextMenuLayoutList.SelectedIndex));

    private void OnContextMenuAddSubmenuClicked(object sender, RoutedEventArgs e)
    {
        var row = _contextMenuEditor.AddSubmenu(ContextMenuLayoutList.SelectedIndex, ContextMenuSubmenuNameBox.Text);
        if (row >= 0)
        {
            ContextMenuSubmenuNameBox.Text = "";
            ShowContextMenuRows(row);
        }
    }

    private void OnContextMenuRenameClicked(object sender, RoutedEventArgs e)
    {
        var row = ContextMenuLayoutList.SelectedIndex;
        if (_contextMenuEditor.Rename(row, ContextMenuSubmenuNameBox.Text))
        {
            ContextMenuSubmenuNameBox.Text = "";
            ShowContextMenuRows(row);
        }
    }

    private void OnContextMenuSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ContextMenuRenameButton.IsEnabled = _contextMenuEditor.CanRename(ContextMenuLayoutList.SelectedIndex);

    private void OnContextMenuResetClicked(object sender, RoutedEventArgs e)
    {
        _contextMenuEditor.Reset();
        ShowContextMenuRows(0);
    }

    /// <summary>Alt with an arrow moves the selected line: up, down, right into the submenu above, left out of its
    /// submenu. Delete removes it.</summary>
    private void OnContextMenuListKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var row = ContextMenuLayoutList.SelectedIndex;
        if (row < 0)
        {
            return;
        }

        if (e.Key == VirtualKey.Delete)
        {
            ShowContextMenuRows(_contextMenuEditor.Remove(row));
            e.Handled = true;
            return;
        }

        if (!IsKeyDown(VirtualKey.Menu))
        {
            return;
        }

        var moved = e.Key switch
        {
            VirtualKey.Up => _contextMenuEditor.MoveUp(row),
            VirtualKey.Down => _contextMenuEditor.MoveDown(row),
            VirtualKey.Right => _contextMenuEditor.MoveIntoSubmenuAbove(row),
            VirtualKey.Left => _contextMenuEditor.MoveOutOfSubmenu(row),
            _ => -2,
        };
        if (moved == -2)
        {
            return;
        }

        e.Handled = true;
        AfterContextMenuEdit(moved);
    }
}
