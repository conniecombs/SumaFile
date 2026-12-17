using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class FilterLibraryDialog : ContentDialog
{
    private readonly FolderFilterPresets _library;
    private readonly IAtomicSettingsBackend _store;
    private bool _refreshing = true;
    private bool _saving;
    private FolderFilterPreset? Selected => Filters.SelectedItem as FolderFilterPreset;
    internal string Query => Expression.Text.Trim();

    internal FilterLibraryDialog(XamlRoot root, string current, FolderFilterPresets library, FileOperationService store)
    {
        _library = library;
        _store = store;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 118, 468, 716);
        Body.Height = Math.Clamp(root.Size.Height - 218, 386, 526);
        Expression.Text = current;
        Refresh(library.Items.FirstOrDefault(item => item.Query == current));
        PrimaryButtonClick += Commit;
        Closing += (_, args) => { if (_saving) args.Cancel = true; };
    }

    private void Refresh(FolderFilterPreset? selected)
    {
        _refreshing = true;
        Filters.ItemsSource = _library.Items;
        Filters.SelectedItem = selected;
        FilterName.Text = selected?.Name ?? "";
        if (selected != null)
        {
            Expression.Text = selected.Query;
            Filters.ScrollIntoView(selected);
        }
        Empty.Visibility = _library.Items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _refreshing = false;
        ValidateInput();
    }

    private void ValidateInput()
    {
        if (_refreshing || _saving) return;
        var error = new FolderFilter(Query).Error;
        var name = FilterName.Text.Trim();
        var renamed = name.Length != 0 && name != Selected?.Name;
        Put.Content = Selected == null ? "Add" : "Update";
        Put.IsEnabled = error == null && name.Length > 0 && Query.Length > 0 && (renamed || Query != Selected?.Query);
        Remove.IsEnabled = Selected != null;
        IsPrimaryButtonEnabled = error == null && !renamed;
        PrimaryButtonText = _library.Changed ? "Save and apply" : Query.Length == 0 ? "Clear filter" : "Apply";
        Status.Text = error ?? (renamed
            ? $"Choose {Put.Content} to keep this name, or clear the name to apply once."
            : _library.Changed ? "Save and apply keeps these changes. Cancel discards them."
            : Put.IsEnabled ? "Choose Update to change the saved filter. Apply uses this query once."
            : "Only this pane changes. Press Escape in the folder to clear its filter.");
    }

    private void ExpressionChanged(TextBox sender, TextBoxTextChangingEventArgs args) => ValidateInput();
    private void NameChanged(TextBox sender, TextBoxTextChangingEventArgs args) => ValidateInput();

    private void Example(object sender, RoutedEventArgs args)
    {
        Refresh(null);
        Expression.Text = (sender as Button)?.Tag as string ?? "";
        Expression.Focus(FocusState.Programmatic);
        Expression.SelectionStart = Expression.Text.Length;
    }

    private void NewClicked(object sender, RoutedEventArgs args)
    {
        Refresh(null);
        FilterName.Focus(FocusState.Programmatic);
    }

    private void ChoiceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_refreshing && Selected is { } selected) Refresh(selected);
    }

    private void PutClicked(object sender, RoutedEventArgs args)
    {
        var item = new FolderFilterPreset(Selected?.Id ?? Guid.NewGuid(), FilterName.Text.Trim(), Query);
        try
        {
            _library.Put(item);
            Refresh(item);
        }
        catch (InvalidDataException error) { Status.Text = error.Message; }
    }

    private void RemoveClicked(object sender, RoutedEventArgs args)
    {
        if (Selected is not { } selected) return;
        _library.Remove(selected.Id);
        Refresh(null);
    }

    private async void Commit(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!_library.Changed) return;
        var wait = args.GetDeferral();
        try
        {
            _saving = true;
            Body.IsHitTestVisible = false;
            IsPrimaryButtonEnabled = false;
            await _library.CommitAsync(_store);
        }
        catch (Exception error)
        {
            args.Cancel = true;
            Status.Text = error.Message;
            IsPrimaryButtonEnabled = true;
        }
        finally
        {
            _saving = false;
            Body.IsHitTestVisible = true;
            wait.Complete();
        }
    }
}
