using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class RatingDialog : ContentDialog
{
    private readonly AnnotationIndex _index;
    private readonly string[] _paths;
    private readonly int? _original;
    private int? _rating;
    private readonly string _note;
    private bool _ready;

    internal RatingDialog(XamlRoot root, AnnotationIndex index, string[] paths, bool offerColumns = false)
    {
        _index = index;
        _paths = paths;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 120, 330, 426);
        Body.MaxHeight = Math.Max(265, root.Size.Height - 210);
        ShowColumns.Visibility = offerColumns ? Visibility.Visible : Visibility.Collapsed;
        Selection.Text = paths.Length == 1 ? Path.GetFileName(paths[0]) : $"{paths.Length:N0} selected items";
        var first = index.Find(paths[0]);
        var rating = first?.Rating ?? 0;
        var note = first?.Note ?? "";
        bool mixedStars = false, mixedNotes = false;
        foreach (var path in paths)
        {
            var item = index.Find(path);
            mixedStars |= (item?.Rating ?? 0) != rating;
            mixedNotes |= (item?.Note ?? "") != note;
            if (mixedStars && mixedNotes) break;
        }
        _rating = _original = mixedStars ? null : rating;
        Stars.Value = rating > 0 && !mixedStars ? rating : -1;
        Replace.Visibility = mixedNotes ? Visibility.Visible : Visibility.Collapsed;
        Replace.IsChecked = !mixedNotes;
        Note.Text = mixedNotes ? "" : note;
        _note = Note.Text;
        // A value can change via keyboard, automation or a pointer. Observe the actual property.
        var listener = Stars.RegisterPropertyChangedCallback(RatingControl.ValueProperty, (_, _) => SetRating());
        Closed += (_, _) => Stars.UnregisterPropertyChangedCallback(RatingControl.ValueProperty, listener);
        _ready = true;
        Update();
    }

    internal AnnotationChange[] Plan() => _index.Plan(_paths,
        _rating == _original ? null : _rating,
        Replace.IsChecked == true && (Replace.Visibility == Visibility.Visible || Note.Text != _note) ? Note.Text : null);

    internal bool RevealColumns => ShowColumns.IsChecked == true;
    private void SetRating()
    {
        if (!_ready) return;
        _rating = Math.Max(0, (int)Stars.Value);
        Update();
    }
    private void ClearRating(object sender, RoutedEventArgs e) => SelectRating(0);
    private void KeepRating(object sender, RoutedEventArgs e) => SelectRating(_original);
    private void SelectRating(int? number)
    {
        _ready = false;
        _rating = number;
        Stars.Value = number > 0 ? number.Value : -1;
        _ready = true;
        Update();
    }

    private void Changed(object sender, RoutedEventArgs args) { if (_ready) Update(); }

    private void Update()
    {
        Note.IsEnabled = Replace.IsChecked == true;
        Counter.Text = Note.IsEnabled ? $"{Note.Text.Length:N0} / 2,048" : "Each item will keep its note";
        RatingSummary.Text = _rating switch
        {
            null => "Different ratings   ·   Keep each rating",
            0 => "No rating",
            1 => "1 star",
            _ => $"{_rating} stars",
        };
        NoRating.IsEnabled = _rating != 0;
        ResetRating.IsEnabled = _rating != _original;
        IsPrimaryButtonEnabled = _rating != _original
            || Note.IsEnabled && (Note.Text != _note || Replace.Visibility == Visibility.Visible);
    }
}

public sealed partial class MainWindow
{
    private async Task RefreshReviewSortAsync()
    {
        if (_search is { IsActive: true } search && search.Projection.Sort is "rating" or "note" or "labels")
            await search.ApplyProjectionAsync(search.Projection);
    }

    private Task EditAnnotationsAsync() => EditAnnotationsAsync(null);

    private async Task EditAnnotationsAsync(string[]? fromCatalog)
    {
        const string title = "Edit rating and note";
        if (_workspace is not { FileOps: { } ops } workspace) return;
        var paths = fromCatalog ?? ActiveSelectedRows.Select(item => item.Path).ToArray();
        if (paths.Length == 0 || (fromCatalog is null && (ArchivePaths.IsInsideArchivePath(workspace.Active.Path)
            || PathRules.IsRecycleBinPath(workspace.Active.Path))))
        {
            ShowMessage(title, "Select one or more files or folders outside archives and the Recycle Bin.", InfoBarSeverity.Informational);
            return;
        }
        var operation = BeginUtilityOperation(nameof(EditAnnotationsAsync));
        try
        {
            var data = workspace.Annotations;
            await data.RefreshAsync(ops, operation.Token);
            if (_workspace != workspace) return;
            if (data.ReadError is { } error) throw new IOException(error);
            var pane = workspace.ActivePane;
            var layout = workspace.ColumnsFor(pane);
            var dialog = new RatingDialog(Content.XamlRoot, data.Index, paths,
                fromCatalog == null && workspace.Pane(pane).View == "details" && (!layout.IsVisible("rating") || !layout.IsVisible("note")));
            if (await DialogHost.ShowAsync(dialog, operation.Token) != ContentDialogResult.Primary || _workspace != workspace) return;
            var changes = dialog.Plan();
            await data.ApplyAsync(ops, changes, workspace.Undo, operation.Token);
            if (_workspace != workspace) return;
            if (dialog.RevealColumns)
            {
                foreach (var (column, offset) in new[] { ("rating", 1), ("note", 2) })
                    if (!layout.IsVisible(column))
                    {
                        workspace.SetColumnVisible(pane, column, true);
                        workspace.MoveColumn(pane, column, offset);
                    }
                _ = RunUiActionAsync("Columns", () => workspace.SaveUiSettingsAsync());
            }
            await RefreshReviewSortAsync();
            SyncFromWorkspace();
            if (data.ReadError is { } problem) ShowMessage(title, $"Saved. Refresh failed. {problem}", InfoBarSeverity.Warning);
            else
            {
                int count = changes.Sum(group => group.Paths.Length);
                SetStatusText(count == 1 ? "Saved the rating and note" : $"Saved ratings and notes for {count:N0} items");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { ShowMessage(title, error.Message, InfoBarSeverity.Error); }
        finally { FinishUtilityOperation(operation); }
    }
}
