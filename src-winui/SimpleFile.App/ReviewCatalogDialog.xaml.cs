using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed class ReviewLine
{
    internal ReviewItem Item { get; }
    internal ReviewLine(ReviewItem item) => Item = item;
    public string Path => Item.Path;
    public string Name => Item.Name;
    public string Summary => Item.Summary;
    public string Score => Item.Rating == 0 ? "Unrated" : $"{Item.Rating} of 5 stars";
    public string Stars => Item.Stars;
}

internal sealed record ReviewFilter(string Query = "", int Minimum = 0, long? Label = null, bool Notes = false, string? PreviousPath = null);

public sealed partial class ReviewCatalogDialog : ContentDialog
{
    private const int PageSize = 120;
    private readonly ReviewCatalog _catalog;
    private readonly Tag[] _labels;
    private readonly Func<string?, Task<string?>> _folder;
    private bool _ready, _saving;
    private int _offset;
    private string? _previousPath;
    private CancellationTokenSource? _pending;
    private ReviewItem[] _matches = [];
    internal ReviewItem? Selected { get; private set; }
    internal bool Reveal { get; private set; }
    internal bool Editing { get; private set; }
    internal string[] Paths => _matches.Select(item => item.Path).ToArray();
    internal ReviewFilter Filter { get; private set; } = new();

    internal ReviewCatalogDialog(XamlRoot root, ReviewCatalog catalog, Tag[] labels, ReviewFilter filter,
        Func<string?, Task<string?>> folder)
    {
        _catalog = catalog;
        _previousPath = filter.PreviousPath;
        _folder = folder;
        _labels = labels;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 130, 380, 832);
        Body.Height = Math.Clamp(root.Size.Height - 216, 332, 604);
        Scope.Text = $"{catalog.Count:N0} saved paths on this PC. You can search without connecting to a drive. Collect saves the matching paths.";
        Query.Text = filter.Query;
        Minimum.SelectedIndex = filter.Minimum;
        Label.ItemsSource = new[] { "All labels" }.Concat(labels.Select(item => item.Name)).ToArray();
        Label.SelectedIndex = Array.FindIndex(labels, item => item.Id == filter.Label) + 1;
        WithNotes.IsChecked = filter.Notes;
        Loaded += (_, _) =>
        {
            _ready = true;
            Query.Focus(FocusState.Programmatic);
            Find(this, new RoutedEventArgs());
        };
        Closing += (_, args) =>
        {
            if (_saving) { args.Cancel = true; _pending?.Cancel(); }
        };
        Closed += (_, _) => { _ready = false; _pending?.Cancel(); };
    }

    private async void Find(object sender, RoutedEventArgs args)
    {
        if (!_ready || _saving) return;
        _pending?.Cancel();
        using var work = new CancellationTokenSource();
        _pending = work;
        var token = work.Token;
        var filter = Filter = new(Query.Text, Math.Max(0, Minimum.SelectedIndex),
            Label.SelectedIndex > 0 ? _labels[Label.SelectedIndex - 1].Id : null, WithNotes.IsChecked == true);
        Counts(false);
        Count.Text = "Filtering…";
        try
        {
            if (ReferenceEquals(sender, Query)) await Task.Delay(130, token);
            var matches = await Task.Run(() => _catalog.Find(filter.Query, filter.Minimum, filter.Label, filter.Notes, token), token);
            if (!_ready || work != _pending || token.IsCancellationRequested) return;
            _matches = matches;
            var index = _previousPath is null ? 0 : Math.Max(0, Array.FindIndex(matches, row => row.Path == _previousPath));
            _previousPath = null;
            Page(index / PageSize * PageSize, index % PageSize);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Count.Text = error.Message; }
        finally { if (work == _pending) _pending = null; }
    }

    private void Back(object sender, RoutedEventArgs args) => Page(Math.Max(0, _offset - PageSize));
    private void Forward(object sender, RoutedEventArgs args) => Page(_offset + PageSize);
    private void Page(int offset, int selected = 0)
    {
        _offset = offset;
        var items = _matches.Skip(_offset).Take(PageSize).Select(item => new ReviewLine(item)).ToArray();
        Matches.ItemsSource = items;
        Matches.SelectedIndex = items.Length > 0 ? selected : -1;
        if (items.Length > 0) Matches.ScrollIntoView(items[selected]);
        Count.Text = _matches.Length == 0 ? _catalog.Count == 0 ? "Select files and choose Edit rating and note or Edit labels."
            : "No matches. Try a different filter." : $"{_offset + 1:N0}–{_offset + items.Length:N0} of {_matches.Length:N0}";
        Counts(true);
    }

    private void Choose(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && _pending == null) Counts(true);
    }

    private void Counts(bool ready)
    {
        Matches.IsEnabled = ready;
        Previous.IsEnabled = ready && _offset > 0;
        Next.IsEnabled = ready && _offset + PageSize < _matches.Length;
        ExportButton.IsEnabled = ready && _matches.Length > 0;
        IsSecondaryButtonEnabled = ExportButton.IsEnabled && _matches.Length <= FileCollection.MaximumItems;
        Selected = ready ? (Matches.SelectedItem as ReviewLine)?.Item : null;
        Change.IsEnabled = IsPrimaryButtonEnabled = Selected is not null;
        FilePath.Text = Selected?.Path ?? "";
        Details.Text = Selected is { } item
            ? string.Join("\n", new[] { item.Labels, item.Note }.Where(s => s.Length != 0)) : "";
        Status.Text = ready && _matches.Length > FileCollection.MaximumItems ? "Narrow the results to collect them." : "";
    }

    private void Go(object sender, Microsoft.UI.Xaml.Input.DoubleTappedRoutedEventArgs e)
    {
        if (Selected == null || !IsPrimaryButtonEnabled ||
            e.OriginalSource is not FrameworkElement { DataContext: ReviewLine row } || row.Item != Selected) return;
        Reveal = true;
        Hide();
    }

    private void Edit(object sender, RoutedEventArgs args) { Editing = true; Hide(); }

    private async void Export(object sender, RoutedEventArgs args)
    {
        if (_saving || _pending != null) return;
        _saving = true;
        Body.IsEnabled = false;
        IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = false;
        using var work = new CancellationTokenSource();
        _pending = work;
        string message = "";
        try
        {
            if (await _folder(null) is not { } folder || work.IsCancellationRequested) return;
            Status.Text = "Saving…";
            message = "Saved " + await ReviewCatalog.ExportAsync(folder, _matches, work.Token);
        }
        catch (OperationCanceledException) { message = "Export canceled."; }
        catch (Exception error) { message = error.Message; }
        finally
        {
            _saving = false;
            _pending = null;
            Body.IsEnabled = true;
            Counts(true);
            Status.Text = message;
            ToolTipService.SetToolTip(Status, message);
        }
    }
}

public sealed partial class MainWindow
{
    private Task FindAnnotationsAsync() => ShowReviewCatalogAsync(PickFolderAsync);

    private async Task ShowReviewCatalogAsync(Func<string?, Task<string?>> pickFolder)
    {
        if (_workspace is not { FileOps: { } ops } workspace) return;
        var filter = new ReviewFilter();
        while (_workspace == workspace)
        {
            await workspace.RefreshLabelsAsync();
            var annotations = workspace.Annotations;
            await annotations.RefreshAsync(ops);
            if (annotations.ReadError is { } error) throw new IOException(error);
            var snapshot = annotations.Index;
            var tags = workspace.FileTags;
            var catalog = await Task.Run(() => new ReviewCatalog(snapshot, tags, default));
            if (_workspace != workspace) return;
            var dialog = new ReviewCatalogDialog(Content.XamlRoot, catalog, workspace.AllTags.ToArray(), filter, pickFolder);
            var result = await DialogHost.ShowAsync(dialog);
            if (_workspace != workspace) return;
            if (result == ContentDialogResult.Secondary)
            {
                await ManageCollectionsAsync(reviewed: dialog.Paths);
                return;
            }
            if (dialog.Selected is not { } selected) return;
            if (dialog.Editing)
            {
                filter = dialog.Filter with { PreviousPath = selected.Path };
                await EditAnnotationsAsync([selected.Path]);
                continue;
            }
            if ((result == ContentDialogResult.Primary || dialog.Reveal) && PathRules.GetParentPath(selected.Path) is { } parent)
            {
                var pane = workspace.ActivePane;
                ClearSearchState();
                workspace.SetFilterQuery(pane, "");
                workspace.SetTagFilter(null);
                await workspace.NavigatePaneAsync(pane, parent);
                if (_workspace == workspace && PathRules.PathsEqual(workspace.Pane(pane).Path, parent))
                    await RevealListedPathAsync(workspace, pane, selected.Path);
            }
            return;
        }
    }
}
