using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class TransferDestinationsDialog
{
    private DestinationList? _removing;
    private bool _loadedLists;
    private bool InLibrary => LibraryPanel.Visibility == Visibility.Visible;

    private void UpdateListButtons(bool idle)
    {
        if (!InLibrary) return;
        var selected = Saved.SelectedItem as DestinationList;
        var enabled = idle && _loadedLists;
        Saved.IsEnabled = enabled && Saved.Items.Count > 0;
        DeleteList.IsEnabled = enabled && selected is not null && _removing is null;
        UseList.IsEnabled = enabled && selected is not null && _removing is null
            && _plan.Targets.Count + selected.Folders.Length <= (Moving ? 1 : TransferDestinations.Maximum);
        ListName.IsEnabled = enabled;
        SaveList.IsEnabled = enabled && _plan.Targets.Count > 0 && !string.IsNullOrWhiteSpace(ListName.Text);
        LeaveList.IsEnabled = RemoveList.IsEnabled = idle;
    }

    private void SwitchPanel(bool lists)
    {
        ShowLists.Content = lists ? "Places" : "Saved lists";
        PlaceEditor.Visibility = Places.Visibility = Message.Visibility = lists ? Visibility.Collapsed : Visibility.Visible;
        LibraryPanel.Visibility = lists ? Visibility.Visible : Visibility.Collapsed;
        SetRemoval(null);
        Refresh();
    }

    private void ToggleLists(object sender, RoutedEventArgs args)
    {
        if (!_ready || _work is not null) return;
        _loadedLists = false;
        SwitchPanel(!InLibrary);
        if (!InLibrary)
        {
            if (Address.IsEnabled) Address.Focus(FocusState.Programmatic);
            return;
        }
        var selected = (Saved.SelectedItem as DestinationList)?.Id;
        Saved.ItemsSource = null;
        ListPaths.Text = "";
        Run(async token =>
        {
            var lists = await _library.LoadAsync(token);
            if (!_ready) return;
            ShowSavedLists(lists, selected);
            LibraryPanel.StartBringIntoView();
        });
    }

    private void ShowSavedLists(DestinationList[] lists, Guid? prefer = null)
    {
        _loadedLists = true;
        Saved.ItemsSource = lists;
        Saved.SelectedItem = lists.FirstOrDefault(list => prefer == list.Id) ?? lists.FirstOrDefault();
        ShowListSelection();
    }

    private void PreviewList(object sender, SelectionChangedEventArgs args)
    {
        if (_ready && InLibrary && _loadedLists) ShowListSelection();
    }

    private void ShowListSelection()
    {
        SetRemoval(null);
        var choice = Saved.SelectedItem as DestinationList;
        ListPaths.Text = choice is null ? "No saved lists yet." : string.Join("\n", choice.Folders.Select(target => target.Path));
        ListStatus.Text = choice is null
            ? _plan.Targets.Count > 0 ? "Name the destinations below to use them again." : "Choose folders under Places, then save them here."
            : Moving && choice.Folders.Length + _plan.Targets.Count > 1 ? "A move needs exactly one destination."
            : choice.Folders.Length + _plan.Targets.Count > TransferDestinations.Maximum ? "Choose up to 16 destinations in total."
            : "Add list checks every folder. Review the destinations before starting.";
        UpdateListButtons(_work is null);
    }

    private void AddList(object sender, RoutedEventArgs args)
    {
        if (Saved.SelectedItem is not DestinationList list || !UseList.IsEnabled) return;
        Run(async token =>
        {
            var added = await _plan.AddListAsync(list, Moving, token);
            if (!_ready) return;
            SwitchPanel(false);
            DisplayAdditions(added);
            Message.Text = $"Added {list.Name}. Review the destination folders before starting.";
        });
    }

    private void ListNameChanged(object sender, TextChangedEventArgs args)
    {
        if (_ready) UpdateListButtons(_work is null);
    }

    private void SaveDestinations(object sender, RoutedEventArgs args)
    {
        var name = ListName.Text.Trim();
        Run(async token =>
        {
            var lists = await _library.SaveAsync(name, _plan, token);
            if (!_ready) return;
            ListName.Text = "";
            ShowSavedLists(lists, lists.Single(list => list.Name == name).Id);
            ListStatus.Text = $"Saved {name}. Choose Places to return to the transfer.";
        });
    }

    private void SetRemoval(DestinationList? list)
    {
        _removing = list;
        Removal.Visibility = list is null ? Visibility.Collapsed : Visibility.Visible;
        SaveRow.Visibility = list is null ? Visibility.Visible : Visibility.Collapsed;
        RemovalPrompt.Text = list is null ? "" : $"Remove “{list.Name}” from saved lists? All folders stay on disk.";
    }

    private void ConfirmRemoval(object sender, RoutedEventArgs args)
    {
        SetRemoval(Saved.SelectedItem as DestinationList);
        UpdateButtons();
    }

    private void KeepList(object sender, RoutedEventArgs args) => ShowListSelection();

    private void RemoveSavedList(object sender, RoutedEventArgs args)
    {
        if (_removing is not { } list || !ReferenceEquals(Saved.SelectedItem, list)) return;
        Run(async token =>
        {
            var lists = await _library.RemoveAsync(list, token);
            if (!_ready) return;
            ShowSavedLists(lists);
            ListStatus.Text = $"Removed {list.Name} from saved lists.";
        });
    }
}
