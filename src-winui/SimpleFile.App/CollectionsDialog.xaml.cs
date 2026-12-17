using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed record CollectionLine(string Name, string Folder, string FullPath, string Note);

public sealed partial class CollectionsDialog : ContentDialog
{
    private readonly CollectionStore _store;
    private readonly Func<string?, Task<string?>> _file;
    private readonly Func<string?, Task<string?>> _folder;
    private readonly string[] _input;
    private CancellationTokenSource? _work;
    private bool _ready;
    private FileCollection? _import;
    private FileCollection? _saved;
    private (FileCollection Before, Guid Revision)? _undo;
    private CollectionReport? _check;
    private string[] Paths => _saved?.Paths ?? _import?.Paths ?? _input;

    internal FileCollection[] LibraryItems { get; private set; }
    internal FileCollection? Selected => _saved;
    internal bool Changed { get; private set; }

    internal CollectionsDialog(XamlRoot root, CollectionStore store, FileCollection[] collections,
        Guid active, string[] input, Func<string?, Task<string?>> file, Func<string?, Task<string?>> folder)
    {
        _store = store;
        _input = input;
        _file = file;
        _folder = folder;
        LibraryItems = collections;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 128, 410, 810);
        Body.Height = Math.Clamp(root.Size.Height - 222, 320, 558);
        Closing += (_, args) =>
        {
            if (_work is null) return;
            args.Cancel = true;
            _work.Cancel();
        };
        Closed += (_, _) => { _ready = false; _filter?.Cancel(); };
        Bind(active);
    }

    private void Bind(Guid selected)
    {
        _ready = false;
        var first = _import is null ? "＋  New collection" : "Review imported collection";
        Library.ItemsSource = new[] { first }.Concat(LibraryItems.Select(item => $"{item.Name}   ·   {item.Paths.Length:N0}")).ToArray();
        Library.SelectedIndex = Array.FindIndex(LibraryItems, item => item.Id == selected) + 1;
        ShowList();
    }

    private void SelectedCollectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready || Library.SelectedIndex < 0) return;
        if (_import is not null && Library.SelectedIndex > 0)
        {
            var id = LibraryItems[Library.SelectedIndex - 1].Id;
            _import = null;
            Bind(id);
            return;
        }
        ShowList();
    }

    private void ShowList()
    {
        _ready = false;
        _check = null;
        _saved = Library.SelectedIndex > 0 ? LibraryItems[Library.SelectedIndex - 1] : null;
        ListName.Text = _saved?.Name ?? _import?.Name ?? "";
        SaveName.Content = _saved != null ? "Rename" : _import != null ? "Save a copy"
            : _input.Length == 0 ? "Create" : $"Create with {_input.Length:N0}";
        ExportButton.IsEnabled = _saved is not null;
        AddButton.Visibility = _saved is not null && _input.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        AddButton.Content = _input.Length == 1 ? "Add 1 item" : $"Add {_input.Length:N0} items";
        DeleteButton.Visibility = _saved is null ? Visibility.Collapsed : Visibility.Visible;
        Problems.Visibility = Visibility.Collapsed;
        Problems.IsChecked = false;
        CheckButton.IsEnabled = _saved is not null && Paths.Length > 0;
        Find.Text = "";
        Hint.Text = _import is not null
            ? "Review the paths first. Opening or checking a saved list can contact network shares."
            : _input.Length > 0
            ? "Name a new collection or choose an existing one above to add these paths. Duplicates are skipped."
            : "Keep files from different folders together. Removing a path here leaves the original on disk.";
        Say(_saved is null ? _import is null ? "Collections save references to the original files and folders." :
            "Import creates a separate list. No paths have been checked." : "Opening a collection shows the original files in the active pane.");
        _ready = true;
        UpdateButtons();
        Filter();
    }

    private void UpdateButtons()
    {
        if (!_ready) return;
        IsPrimaryButtonEnabled = _work is null && _saved is { Paths.Length: > 0 };
        SaveName.IsEnabled = ListName.Text.Trim().Length > 0 && ListName.Text.Trim() != _saved?.Name;
        UndoButton.IsEnabled = _work is null;
        UndoButton.Visibility = _undo is null ? Visibility.Collapsed : Visibility.Visible;
        ChangeButton.IsEnabled = _saved != null && References.SelectedItems.Count == 1;
        RemoveButton.IsEnabled = _saved != null && References.SelectedItems.Count > 0;
    }

    private void NameChanged(object sender, TextChangedEventArgs e) => UpdateButtons();
    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void Say(string message)
    {
        Status.Text = message;
        ToolTipService.SetToolTip(Status, message);
    }

    private async Task WorkAsync(Func<CancellationToken, Task> action)
    {
        if (_work is not null || !_ready) return;
        using var source = new CancellationTokenSource();
        _work = source;
        CloseButtonText = "Cancel";
        Busy.Visibility = Visibility.Visible;
        Busy.IsActive = true;
        Editor.IsEnabled = false;
        UpdateButtons();
        try { await action(source.Token); }
        catch (OperationCanceledException) { Say("Cancelled."); }
        catch (Exception error) { Say(error.Message); }
        finally
        {
            _work = null;
            Busy.IsActive = false;
            Busy.Visibility = Visibility.Collapsed;
            Editor.IsEnabled = true;
            CloseButtonText = "Close";
            UpdateButtons();
        }
    }

    private async Task StoreAsync(FileCollection next, string message, CancellationToken token, bool undo = false)
    {
        var old = _saved;
        LibraryItems = await _store.SaveAsync(next, token);
        Changed = true;
        _import = null;
        Bind(next.Id);
        _undo = !undo && old is not null && old.Id == next.Id ? (old, _saved!.Revision) : null;
        Say(message);
    }

    private void SaveList(object sender, RoutedEventArgs args) => _ = WorkAsync(async token =>
    {
        var name = ListName.Text;
        var current = _saved;
        var paths = Paths;
        var candidate = current is not null ? current with { Name = name }
            : await Task.Run(() => FileCollection.Create(name, paths), token);
        await StoreAsync(candidate, $"Saved {candidate.Name} · {candidate.Paths.Length:N0} items", token);
    });

    private void AddItems(object sender, RoutedEventArgs args) => _ = WorkAsync(async token =>
    {
        if (_saved is not { } current) return;
        var updated = await Task.Run(() => current.Add(_input), token);
        int added = updated.Paths.Length - current.Paths.Length;
        if (added == 0) { Say("All these paths are already in this collection."); return; }
        var skipped = _input.Length - added;
        await StoreAsync(updated, $"Added {added:N0} to {current.Name}" + (skipped > 0 ? $" · {skipped:N0} duplicates skipped" : ""), token);
    });

    private void DeleteList(object sender, RoutedEventArgs args) => _ = WorkAsync(async token =>
    {
        DeleteButton.Flyout.Hide();
        if (_saved is not { } current) return;
        LibraryItems = await _store.DeleteAsync(current, token);
        Changed = true;
        _undo = (current, Guid.Empty);
        Bind(Guid.Empty);
        Say($"Deleted the list “{current.Name}”. All originals are unchanged.");
    });

    private void RemoveItems(object sender, RoutedEventArgs args) => _ = WorkAsync(async token =>
    {
        if (_saved is not { } current) return;
        var paths = References.SelectedItems.OfType<CollectionLine>().Select(row => row.FullPath).ToArray();
        if (paths.Length == 0) return;
        var next = await Task.Run(() => current.Remove(paths), token);
        await StoreAsync(next, $"Removed {paths.Length:N0} from the collection. All originals are unchanged.", token);
    });

    private void RelinkFile(object sender, RoutedEventArgs args) => Relink(_file);
    private void RelinkFolder(object sender, RoutedEventArgs args) => Relink(_folder);

    private void Relink(Func<string?, Task<string?>> pick) => _ = WorkAsync(async token =>
    {
        if (_saved is not { } current || References.SelectedItems.Count != 1
            || References.SelectedItems[0] is not CollectionLine row) return;
        if (await pick(null) is not { } next || next == row.FullPath) return;
        var changed = await Task.Run(() =>
        {
            var updated = (current with { Paths = [] }).Add(current.Paths.Select(path => path == row.FullPath ? next : path));
            if (updated.Paths.Length != current.Paths.Length) throw new InvalidDataException("That path is already in this list.");
            return updated;
        }, token);
        await StoreAsync(changed, $"Relinked {row.Name} to {next}", token);
    });

    private void UndoEdit(object sender, RoutedEventArgs args) => _ = WorkAsync(async token =>
    {
        if (_undo is not { } edit) return;
        await StoreAsync(edit.Before with { Revision = edit.Revision }, $"Restored {edit.Before.Name}.", token, true);
    });

    private void ImportList(object sender, RoutedEventArgs args) => _ = WorkAsync(async token =>
    {
        if (await _file(null) is not { } path) return;
        var imported = await Task.Run(() => FileCollection.Read(path, token), token);
        token.ThrowIfCancellationRequested();
        _import = imported;
        Bind(Guid.Empty);
    });

    private void ExportList(object sender, RoutedEventArgs args) => _ = WorkAsync(async token =>
    {
        if (_saved is not { } current) return;
        Say("Choose where to write the full paths. The exported list contains no file contents.");
        if (await _folder(null) is not { } folder) return;
        var path = await Task.Run(() => current.Export(folder, token), token);
        Say($"Saved {path}");
    });

    private void CheckAll(object sender, RoutedEventArgs args) => _ = WorkAsync(async token =>
    {
        if (_saved is not { } current) return;
        Say($"Checking {Paths.Length:N0} paths…");
        var job = _work;
        var progress = new Progress<int>(count =>
        {
            if (_work == job && !token.IsCancellationRequested) Say($"Checked {count:N0} of {Paths.Length:N0}");
        });
        _check = await new CollectionReader().ReadAsync(current, progress, token);
        int total = _check.Unavailable.Count;
        Problems.Visibility = total == 0 ? Visibility.Collapsed : Visibility.Visible;
        Problems.Content = $"Unavailable ({total:N0})";
        Problems.IsChecked = false;
        Filter();
        Say(total > 0 ? $"{total:N0} unavailable · Select a path to relink it, or leave it for later." : "All paths are available.");
    });
}
