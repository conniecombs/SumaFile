using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

/// <summary>Owns the overlay, its selection, and the focus it borrows from this window.</summary>
internal sealed class CommandPalettePresenter(
    Grid overlay, TextBox input, ListView list, TextBlock empty, TextBlock count,
    Func<IEnumerable<AppCommand>> catalog, Func<string, Task> run, Action focusActivePane)
{
    private Control? _returnFocus;
    private bool _settingQuery;
    internal bool IsOpen { get; private set; }
    internal IReadOnlyList<AppCommand> Commands { get; private set; } = [];

    internal void Open(string query)
    {
        if (!IsOpen) _returnFocus = FocusManager.GetFocusedElement(overlay.XamlRoot) as Control;
        IsOpen = true;
        overlay.Visibility = Visibility.Visible;
        _settingQuery = true;
        try { input.Text = query; }
        finally { _settingQuery = false; }
        Refresh(query);
        input.Focus(FocusState.Programmatic);
        input.SelectAll();
    }

    internal void Close()
    {
        if (!IsOpen) return;
        IsOpen = false;
        overlay.Visibility = Visibility.Collapsed;
        var previous = _returnFocus;
        _returnFocus = null;
        if (previous is { IsLoaded: true, IsEnabled: true } && previous.XamlRoot == overlay.XamlRoot
            && previous.Focus(FocusState.Keyboard)) return;
        focusActivePane();
    }

    internal void Refresh(string query)
    {
        if (_settingQuery) return;
        Commands = AppCommandCatalog.PaletteMatches(catalog(), query);
        list.ItemsSource = Commands;
        empty.Visibility = Commands.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        count.Text = Commands.Count == 1 ? "1 command" : $"{Commands.Count:N0} commands";
        if (Commands.Count > 0) Select(0);
    }

    private void Select(int index)
    {
        list.SelectedIndex = index;
        list.ScrollIntoView(Commands[index]);
    }

    internal Task HandleKeyAsync(KeyRoutedEventArgs args)
    {
        if (!IsOpen || args.Key is not (VirtualKey.Escape or VirtualKey.Enter or VirtualKey.Up or VirtualKey.Down))
            return Task.CompletedTask;

        args.Handled = true;
        if (args.Key == VirtualKey.Enter) return ExecuteAsync(list.SelectedItem as AppCommand);
        if (args.Key == VirtualKey.Escape) Close();
        else if (Commands.Count > 0)
        {
            var next = list.SelectedIndex + (args.Key == VirtualKey.Up ? -1 : 1);
            Select(next < 0 ? Commands.Count - 1 : next % Commands.Count);
        }
        return Task.CompletedTask;
    }

    internal Task ExecuteAsync(AppCommand? command)
    {
        if (!IsOpen || command is null) return Task.CompletedTask;
        Close();
        return run(command.Id);
    }
}
