using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using Windows.System;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private void OnSearchResultsChanged(object? sender, SearchResultsChangedEventArgs e)
    {
        // Rebind both controls before the first batch. A paged folder uses its
        // own vector and a new search may have moved to the opposite pane.
        if (e.Results.Count == 0) SyncFromWorkspace();
        else ApplyColumnWidths();
        ApplySearchRows();
    }

    private void OnSearchCleared(object? sender, EventArgs e)
    {
        // A finished search returns the omnibar to Path mode.
        if (_omnibarMode == OmnibarMode.Search)
        {
            SetOmnibarMode(OmnibarMode.Navigate, focus: false);
        }

        SyncFromWorkspace();
    }

    private void OnSearchPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_search is null)
        {
            return;
        }

        if (e.PropertyName == nameof(SearchViewModel.StatusText))
        {
            SetStatusText(_search.StatusText);
        }
        else if (e.PropertyName is nameof(SearchViewModel.CanCancel) or nameof(SearchViewModel.Pane))
        {
            UpdateSearchCancelButtons();
            // The final empty batch arrives before CanCancel changes. Cancellation may send no further rows.
            UpdateEmptyStates();
            return;
        }
        UpdatePaneContextBars();
    }

    private void OnViewModelMessageRequested(object? sender, ViewModelMessageEventArgs e)
    {
        ShowMessage(e.Title, e.Message, InfoBarSeverity.Error);
    }

    private void OnContentSearchToggle(object sender, RoutedEventArgs e)
    {
        if (_search is null)
        {
            return;
        }

        _search.ContentSearch = ContentSearchButton.IsChecked == true;
        SetStatusText(_search.ContentSearch
            ? "Search includes text under 2 MB. Online-only files follow the download setting."
            : "Find in folder matches filenames only");
    }

    private Task StartSearchAsync(PaneId? requestedPane = null)
    {
        if (_search is null)
        {
            return Task.CompletedTask;
        }

        return _search.StartAsync(requestedPane, DispatchToUi);
    }

    private void ApplySearchRows()
    {
        if (_search is null)
        {
            return;
        }

        // A batch extends the list, so the rows already shown are left alone: the pane keeps its
        // scroll position and its selection while a search is still finding files.
        var pane = _search.Pane == PaneId.Secondary ? PaneId.Secondary : PaneId.Primary;
        var rows = pane == PaneId.Secondary ? SecondaryFiles : PrimaryFiles;
        var details = pane == PaneId.Secondary ? SecondaryDetailsFileList : PrimaryDetailsFileList;
        var list = pane == PaneId.Secondary ? SecondaryFileList : PrimaryFileList;
        var applying = _applyingWorkspace;
        _applyingWorkspace = true;
        details.BeginUpdate();
        try
        {
            if (!BindLargeSearch(pane, rows, details, list))
            {
                // A batch that only adds results gets rows for those results alone. Every batch used to make a row
                // of every result so far, to find that all but the last few were there: for a thousand results in
                // batches of 32, seventeen thousand rows made to add a thousand.
                var results = _search.Results;
                var extends = list.ItemsSource is not VirtualRowList && rows.Count <= results.Count
                    && (rows.Count == 0 || SameFileRow(rows[0], SearchRowFrom(results[0], pane)));
                for (var index = 1; extends && index < rows.Count; index++)
                {
                    extends = string.Equals(rows[index].Path, results[index].Path, StringComparison.Ordinal);
                }

                if (extends)
                {
                    for (var index = rows.Count; index < results.Count; index++)
                    {
                        rows.Add(SearchRowFrom(results[index], pane));
                    }
                }
                else
                {
                    var selected = list.SelectedItems.OfType<FileRow>().Select(row => row.Path).ToHashSet(StringComparer.Ordinal);
                    ReplaceIfChanged(
                        rows,
                        results.Select(result => SearchRowFrom(result, pane)).ToList(),
                        SameFileRow);
                    if (list.ItemsSource is VirtualRowList)
                    {
                        if (_rangeLoads.Remove(pane, out var pending)) pending.Cancel();
                        details.ItemsSource = rows;
                        list.ItemsSource = rows;
                    }
                    list.SelectedItems.Clear();
                    if (selected.Count > 0)
                        foreach (var row in rows.Where(row => selected.Contains(row.Path))) list.SelectedItems.Add(row);
                }
            }
        }
        finally
        {
            try { details.EndUpdate(); }
            finally { _applyingWorkspace = applying; }
        }

        var suffix = _search.UseIndex ? " (indexed)" : "";
        if (_search.Source == ResultSource.Search)
            SetCountText(_search.ResultCount == 1 ? $"1 search result{suffix}" : $"{_search.ResultCount:N0} search results{suffix}");
        else SetCountText(_search.ResultCount == 1 ? "1 item" : $"{_search.ResultCount:N0} items");
        UpdateEmptyStates();
    }

    private Task CancelActiveSearchAsync() =>
        _search?.CancelActiveAsync() ?? Task.CompletedTask;

    private void ClearSearchState() =>
        _search?.ClearState();

    private async void OnCancelSearchClick(object sender, RoutedEventArgs e)
    {
        await RunUiActionAsync("Cancel search", CancelActiveSearchAsync);
    }
}
