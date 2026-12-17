using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class PaneContextBar : UserControl
{
    public PaneContextBar()
    {
        InitializeComponent();
        foreach (var (column, title) in new (string, string)[] { ("name", "Name"), ("size", "Size"),
            ("date", "Date modified"), ("extension", "Extension"), ("parent", "Parent folder"), ("path", "Full path") })
        {
            var item = new MenuFlyoutItem { Tag = column, Text = title };
            item.Click += (_, _) => OrderRequested?.Invoke(column);
            ResultSortMenu.Items.Add(item);
        }
    }

    private bool _updating;
    private SearchViewModel? _model;
    private int _version;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _filterDelay;
    private string? _lastFilter;
    private string? _filterProblem;
    internal event Action<ResultKind, string>? ProjectionRequested;
    internal event Action<string>? OrderRequested;
    internal TextBox ProjectionBox => ResultFilter;
    internal Button Collections => CollectionButton;
    internal Button ViewMatch => ViewMatchButton;
    internal Button RemoveReferences => DropReferences;
    internal ComboBox KindPicker => ResultKinds;

    private void OnResultTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updating || _model is null || _model.CanCancel) return;
        if (_filterDelay is null)
        {
            _filterDelay = DispatcherQueue.CreateTimer();
            _filterDelay.Interval = TimeSpan.FromMilliseconds(145);
            _filterDelay.IsRepeating = false;
            _filterDelay.Tick += (_, _) => SendFilter();
        }
        _filterDelay.Stop();
        _filterDelay.Start();
    }

    private void OnResultKindsChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating && _model is not null) SendFilter();
    }

    private void SendFilter()
    {
        _filterDelay?.Stop();
        if (_model is { CanCancel: false, IsActive: true } && ResultKinds.SelectedIndex >= 0)
            ProjectionRequested?.Invoke((ResultKind)ResultKinds.SelectedIndex, ResultFilter.Text);
    }

    // A sort may arrive during the typing delay or while an earlier projection
    // is running. Use the visible filter and the most recent sort direction.
    internal ResultProjection ForSort(SearchViewModel view, string column)
    {
        _filterDelay?.Stop();
        var next = view.RequestedProjection.OrderBy(column);
        return _model == view && _version == view.ViewVersion && ResultKinds.SelectedIndex >= 0
            ? next with { Kind = (ResultKind)ResultKinds.SelectedIndex, Filter = ResultFilter.Text }
            : next;
    }

    private FileRow? _excerptRow;

    internal void ShowMatch(FileRow? row)
    {
        if (row?.Hit == null) row = null;
        if (_excerptRow == row) return;
        _excerptRow = row;
        MatchPreview.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        LineNumber.Text = row?.Hit is { } match ? $"Line {match.Line:N0}" : "";
        BeforeHit.Text = row?.Hit?.Before ?? "";
        Hit.Text = row?.Hit?.Matched ?? "";
        AfterHit.Text = row?.Hit?.After ?? "";
        ToolTipService.SetToolTip(MatchPreview, row?.SearchTip);
    }

    internal void ShowView(SearchViewModel? view)
    {
        if (view is null && _model is null) return;
        if (!ReferenceEquals(view, _model) || _version != view?.ViewVersion)
        {
            _filterDelay?.Stop();
            _model = view;
            _version = view?.ViewVersion ?? 0;
            if (view is null) return;
            _updating = true;
            try
            {
                ResultKinds.SelectedIndex = (int)view.Projection.Kind;
                ResultFilter.Text = view.Projection.Filter;
            }
            finally { _updating = false; }
        }
        if (view is null) return;
        ResultFilter.IsEnabled = ResultKinds.IsEnabled = OrderButton.IsEnabled = !view.CanCancel;
        var collection = view.Source == ResultSource.Collection;
        CollectionButton.Content = collection ? "Manage…" : "Collect…";
        CollectionButton.IsEnabled = !view.CanCancel && (collection || view.ResultCount > 0);
        var help = collection ? "Manage collections" : "Save all filtered results to a collection";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CollectionButton, help);
        ToolTipService.SetToolTip(CollectionButton, help);
        DropReferences.Visibility = collection ? Visibility.Visible : Visibility.Collapsed;
        DropReferences.IsEnabled = !view.CanCancel && view.ResultCount > 0;
        RefineButton.Visibility = collection ? Visibility.Collapsed : Visibility.Visible;
        SaveSmartFolderButton.Visibility = collection ? Visibility.Collapsed : Visibility.Visible;

        var order = view.Projection;
        var noun = collection ? view.CollectionName : view.Source == ResultSource.FlatView ? "Flat view" : "";
        if (!string.IsNullOrEmpty(noun)) SearchText.Text = noun;
        if (view.ResultCount != view.SourceCount || view.Source != ResultSource.Search)
        {
            var count = view.ResultCount == view.SourceCount ? view.SourceCount == 1 ? "1 item" : $"{view.SourceCount:N0} items"
                : $"{view.ResultCount:N0} of {view.SourceCount:N0}";
            SearchScope.Text = collection ? $"{count} · Collection" : $"{count} · {_provider} · {view.Root}";
        }
        ToolTipService.SetToolTip(SearchText, SearchText.Text);
        ToolTipService.SetToolTip(SearchScope, SearchScope.Text);
        foreach (var item in ResultSortMenu.Items.OfType<MenuFlyoutItem>())
        {
            var title = item.Text.TrimEnd(' ', '↑', '↓');
            item.Text = item.Tag as string == order.Sort ? title + (order.Ascending ? " ↑" : " ↓") : title;
        }
    }

    public event EventHandler? Refine;
    private void OnRefine(object sender, RoutedEventArgs e) => Refine?.Invoke(this, EventArgs.Empty);

    private string _provider = "";
    internal void SetCoverage(string text, bool indexed, bool running)
    {
        _provider = indexed ? "Windows index · Recent changes may be missing" : "Live scan";
        if (CoverageText.Text != text) CoverageText.Text = text;
        CoverageText.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RefineButton.IsEnabled = !running;
        ToolTipService.SetToolTip(RefineButton, indexed
            ? "Windows Search index · Change filters or rescan the live folder"
            : "Live folder search · Change limits, depth, dates, size or file types");
    }

    public event EventHandler? ClearFilter;
    public event EventHandler? ReturnToFolder;
    public event EventHandler? SaveSmartFolder;
    internal Button ClearButton => FilterClearButton;
    internal Button ReturnButton => ReturnFolderButton;
    internal Button SaveSmartFolderBannerButton => SaveSmartFolderButton;

    public void Update(
        string filter,
        int visibleCount,
        int? totalCount,
        bool searching,
        string query,
        string root,
        bool running,
        string? activeLabel = null)
    {
        var hasTextFilter = !string.IsNullOrWhiteSpace(filter);
        var hasLabelFilter = !string.IsNullOrWhiteSpace(activeLabel);
        var filtered = hasTextFilter || hasLabelFilter;
        Visibility = filtered || searching ? Visibility.Visible : Visibility.Collapsed;
        FilterRow.Visibility = filtered ? Visibility.Visible : Visibility.Collapsed;
        FilterText.Text = hasTextFilter && hasLabelFilter
            ? $"Filter: {filter} · Label: {activeLabel}"
            : hasLabelFilter
                ? $"Label: {activeLabel}"
                : $"Filter: {filter}";
        ToolTipService.SetToolTip(FilterText, FilterText.Text);
        if (_lastFilter != filter)
        {
            _lastFilter = filter;
            _filterProblem = hasTextFilter ? new FolderFilter(filter).Error : null;
            ToolTipService.SetToolTip(FilterCount, _filterProblem);
        }
        FilterCount.Text = searching ? "Applies when you return to the folder"
            : _filterProblem is { } error ? error
            : totalCount.HasValue ? $"{visibleCount:N0} of {totalCount:N0} item{(totalCount == 1 ? "" : "s")}"
            : visibleCount == 1 ? "1 match" : $"{visibleCount:N0} matches";
        SearchRow.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        SearchText.Text = $"{(running ? "Searching" : "Search")}: {query}";
        ToolTipService.SetToolTip(SearchText, SearchText.Text);
        SaveSmartFolderButton.IsEnabled = searching && !string.IsNullOrWhiteSpace(query);
        SearchScope.Text = $"{SearchViewModel.FormatResultCount(visibleCount)} · {_provider} · {root}";
        ToolTipService.SetToolTip(SearchScope, root);
    }

    private void OnClearFilter(object sender, RoutedEventArgs e) => ClearFilter?.Invoke(this, EventArgs.Empty);
    private void OnReturnToFolder(object sender, RoutedEventArgs e) => ReturnToFolder?.Invoke(this, EventArgs.Empty);
    private void OnSaveSmartFolder(object sender, RoutedEventArgs e) => SaveSmartFolder?.Invoke(this, EventArgs.Empty);
}
