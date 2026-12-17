using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;
using Windows.UI.Core;

namespace SimpleFile.App;

internal enum BranchTarget { Same, Tab, Other }

public sealed partial class FolderBranchPicker : UserControl
{
    private sealed record Row(string Name, string Marker)
    {
        public override string ToString() => Marker.Length == 0 ? Name : $"{Name}, {Marker}";
    }

    private readonly string _parent;
    private readonly string? _current;
    private readonly bool _hidden, _natural;
    private readonly Action<string, BranchTarget> _choose;
    private CancellationTokenSource? _reading;
    private FolderNames? _all;
    private bool _active;

    internal FolderBranchPicker(string parent, string? current, bool hidden, bool natural, Action<string, BranchTarget> choose)
    {
        _parent = parent;
        _current = current;
        _hidden = hidden;
        _natural = natural;
        _choose = choose;
        InitializeComponent();
        Heading.Text = $"Folders in {PathRules.Basename(parent)}";
        ToolTipService.SetToolTip(Heading, parent);
    }

    internal void Begin()
    {
        _active = true;
        Filter.Focus(FocusState.Programmatic);
        Load(false);
    }

    internal void End()
    {
        _active = false;
        _reading?.Cancel();
        _all = null;
    }

    private void Refresh(object sender, RoutedEventArgs args)
    {
        _all = null;
        Load(false);
    }

    private void FilterChanged(object sender, TextChangedEventArgs args) => Load(true);

    private async void Load(bool typing)
    {
        if (!_active) return;
        _reading?.Cancel();
        using var request = new CancellationTokenSource();
        _reading = request;
        var query = Filter.Text.Trim();
        try
        {
            var token = request.Token;
            var source = _all;
            if (source is null)
            {
                Choices.ItemsSource = null;
                Status.Text = "Reading folders…";
                if (typing) await Task.Delay(160, token);
                source = await FolderNames.ReadAsync(_parent, query, _hidden, _natural, token);
                token.ThrowIfCancellationRequested();
                if (query.Length == 0 && !source.Partial) _all = source;
            }
            var (names, count) = source.Filter(query);
            var rows = names.Select(name => new Row(name, name == _current ? "Current" : "")).ToArray();
            Choices.ItemsSource = rows;
            if (rows.Length > 0)
            {
                var selected = query.Length == 0 ? Array.FindIndex(rows, row => row.Name == _current) : -1;
                Choices.SelectedIndex = Math.Max(0, selected);
                Choices.ScrollIntoView(Choices.SelectedItem);
            }
            Status.Text = count == 0 ? (query.Length == 0 ? "No subfolders here." : "No matching folders.")
                : source.Partial ? $"Showing {rows.Length:N0} folders. Type more of the name to search further."
                : count > rows.Length ? $"Showing {rows.Length:N0} of {count:N0} folders. Type to narrow the list."
                : count == 1 ? "1 folder" : $"{count:N0} folders";
            ToolTipService.SetToolTip(Status, null);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (!_active || _reading != request) return;
            Status.Text = error is TimeoutException ? "This folder is slow to respond. Refresh to try again."
                : $"Couldn’t read subfolders. {error.Message}";
            ToolTipService.SetToolTip(Status, Status.Text);
        }
        finally
        {
            if (_reading == request) _reading = null;
        }
    }

    private void Selected(object sender, SelectionChangedEventArgs args) =>
        NewTab.IsEnabled = Other.IsEnabled = Go.IsEnabled = Choices.SelectedItem is Row;

    private void Choose(object sender, RoutedEventArgs args)
    {
        if (Choices.SelectedItem is Row row)
            Open(row, ReferenceEquals(sender, NewTab) ? BranchTarget.Tab : ReferenceEquals(sender, Other) ? BranchTarget.Other : BranchTarget.Same);
    }

    private void ChooseFolder(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is Row row) Open(row, Modifiers());
    }

    private static BranchTarget Modifiers()
    {
        static bool Down(VirtualKey key) =>
            InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
        return Down(VirtualKey.Control) ? BranchTarget.Tab : Down(VirtualKey.Shift) ? BranchTarget.Other : BranchTarget.Same;
    }

    private void OnFilterKey(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == VirtualKey.Enter)
        {
            args.Handled = true;
            if (Choices.SelectedItem is Row row) Open(row, Modifiers());
        }
        else if (args.Key is VirtualKey.Up or VirtualKey.Down && Choices.Items.Count > 0)
        {
            args.Handled = true;
            Choices.SelectedIndex = Math.Clamp(Choices.SelectedIndex + (args.Key == VirtualKey.Up ? -1 : 1), 0, Choices.Items.Count - 1);
            Choices.ScrollIntoView(Choices.SelectedItem);
        }
    }

    private void Open(Row row, BranchTarget target)
    {
        if (!_active || _reading is not null) return;
        _choose(Path.Combine(_parent, row.Name), target);
    }
}
