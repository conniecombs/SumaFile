using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Windows.System;

namespace SimpleFile.App;

public sealed partial class SearchEverywhereDialog : ContentDialog
{
    private readonly FileNameCatalog _catalog;
    private readonly FileNameMonitor _monitor;
    private readonly UiActionRunner _uiActions;
    private bool _initialized;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _query;
    private CancellationTokenSource? _scan;
    private IReadOnlyList<IndexedLocation> _locations = [];
    private readonly Func<Task<string?>> _choose;
    internal FileNameHit? Choice => Results.SelectedItem as FileNameHit;
    internal bool OpenChoice { get; private set; }

    internal SearchEverywhereDialog(XamlRoot root, FileNameCatalog catalog, FileNameMonitor monitor,
        Func<Task<string?>> choose, string initial = "", bool showLocations = false)
    {
        _catalog = catalog;
        _monitor = monitor;
        _choose = choose;
        _uiActions = new((_, message) => IndexStatus.Text = message);
        InitializeComponent();
        XamlRoot = root;
        Adapt(root);
        // TextChanged can be skipped before a just-expanded text field has a
        // template. Listen to its value even during the first layout pass.
        foreach (var box in new[] { Extension, AtLeast, AtMost })
            box.RegisterPropertyChangedCallback(TextBox.TextProperty, (_, _) => Search());
        _initialized = true;
        Sources.IsExpanded = showLocations;
        LocationScroll.Visibility = showLocations ? Visibility.Visible : Visibility.Collapsed;
        Opened += async (_, _) =>
        {
            root.Changed += OnRootSize;
            // Another window may have opted into live indexing after startup.
            _monitor.Start();
            Query.Text = initial;
            Query.SelectionStart = initial.Length;
            Query.Focus(FocusState.Programmatic);
            Search();
            await _uiActions.RunAsync("List indexed locations", ListLocationsAsync,
                message => { Sources.IsExpanded = true; IndexStatus.Text = message; });
        };
        Closed += (_, _) =>
        {
            root.Changed -= OnRootSize;
            _uiActions.Close();
            _lifetime.Cancel();
            _scan?.Cancel();
            _query?.Cancel();
        };
        SecondaryButtonClick += (_, _) => OpenChoice = true;
    }

    private void OnRootSize(XamlRoot root, XamlRootChangedEventArgs args) => Adapt(root);

    private void Adapt(XamlRoot root)
    {
        var width = Math.Clamp(root.Size.Width - 140, 330, 780);
        var height = Math.Clamp(root.Size.Height - 220, 260, 600);
        if (Body.Width == width && Body.Height == height) return;
        var widthChanged = Body.Width != width;
        Body.Width = width;
        Body.Height = height;
        if (widthChanged && _locations.Count != 0) SetLocationCaptions(Locations.SelectedIndex);
        var narrow = width < 685;
        Kind.Width = narrow ? 116 : 158;
        Extension.Width = narrow ? 76 : 90;
        AtLeast.Width = AtMost.Width = narrow ? 68 : 100;
        From.Width = Through.Width = narrow ? 164 : 196;
        HiddenItems.Content = narrow ? "Hidden" : "Include hidden";
        AutomationProperties.SetName(HiddenItems, "Include hidden items");
        WindowsToggle.Content = width < 450 ? "Windows" : "Windows index";
        var compact = height < 470;
        LocationScroll.MaxHeight = Math.Clamp(height - (compact ? 162 : 184), 82, 305);
        ScopeHint.Text = compact ? "Choose local folders. Removing a location keeps your files."
            : "Save names and file details from a local folder or fixed drive. File contents stay out of the index. Removing a location leaves its files in place.";
        Exclusions.Header = compact ? null : "Skip patterns";
        Exclusions.PlaceholderText = compact ? "Skip patterns, e.g. *.tmp; Cache\\" : "*.tmp; Cache\\; *.bak";
    }

    private void OnPathChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is TextBlock label && args.NewValue is FileNameHit hit)
            label.Text = PathCaptionView.Fit(hit.Location, label.ActualWidth, label.FontSize);
    }

    private void OnPathSize(object sender, SizeChangedEventArgs args)
    {
        if (sender is TextBlock { DataContext: FileNameHit hit } label && args.NewSize.Width != args.PreviousSize.Width)
            label.Text = PathCaptionView.Fit(hit.Location, args.NewSize.Width, label.FontSize);
    }

    private bool _updatingCaptions;
    private void SetLocationCaptions(int index)
    {
        // Resizing must not pick another root or discard edits to skip patterns.
        _updatingCaptions = true;
        try
        {
            var measure = PathCaptionView.Measure(Locations.FontSize);
            Locations.ItemsSource = _locations.Select(location =>
            {
                var count = $"   ·   {location.Entries:N0} names";
                var width = Math.Max(72, Body.Width - measure(count) - 110);
                return PathCaption.Fit(location.Path, width, measure) + count;
            }).ToArray();
            Locations.SelectedIndex = index;
        }
        finally { _updatingCaptions = false; }
    }

    private void OnSelected(object sender, SelectionChangedEventArgs e) =>
        IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = Choice is not null;

    private void OnOpen(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (Choice is null) return;
        OpenChoice = true;
        Hide();
    }

    private void OnQueryKey(object sender, KeyRoutedEventArgs args)
    {
        if (Results.Items.Count == 0 || args.Key is not (VirtualKey.Enter or VirtualKey.Down)) return;
        args.Handled = true;
        Results.SelectedIndex = 0;
        Results.Focus(FocusState.Keyboard);
    }

    private void OnQuery(object sender, TextChangedEventArgs e) => Search();
    private void OnSourceChanged(object sender, RoutedEventArgs e) => Search();

    private void OnFilters(object sender, RoutedEventArgs args)
    {
        if (!_initialized) return;
        var shown = FilterToggle.IsChecked == true;
        if (shown) Sources.IsExpanded = false;
        FilterRow.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        if (shown) DispatcherQueue.TryEnqueue(Search);
    }

    private void OnExpanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        FilterToggle.IsChecked = false;
        FilterRow.Visibility = Visibility.Collapsed;
        LocationScroll.Visibility = Visibility.Visible;
    }

    private void OnCollapsed(Expander sender, ExpanderCollapsedEventArgs args)
    {
        if (!sender.IsExpanded) LocationScroll.Visibility = Visibility.Collapsed;
    }

    private void OnFilterSelection(object sender, SelectionChangedEventArgs args) => Search();
    private void OnDate(CalendarDatePicker sender, CalendarDatePickerDateChangedEventArgs args) => Search();

    private void OnClear(object sender, RoutedEventArgs args)
    {
        Kind.SelectedIndex = 0;
        AtLeast.Text = AtMost.Text = Extension.Text = "";
        From.Date = Through.Date = null;
        HiddenItems.IsChecked = false;
        Search();
    }

    private async void OnLive(object sender, RoutedEventArgs args)
    {
        if (Location is { } loc)
            await _uiActions.RunAsync("Update live index", () => ScanAsync(loc.Path, updateLive: true));
    }

    private NameSearchFilters Filters()
    {
        static long? Bytes(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            if (!decimal.TryParse(text, out var mb) || mb < 0 || mb > long.MaxValue / 1_000_000m)
                throw new ArgumentException("Enter a nonnegative size in MB.");
            return (long)(mb * 1_000_000m);
        }

        var folders = Kind.SelectedIndex == 2;
        var lower = folders ? null : Bytes(AtLeast.Text);
        var upper = folders ? null : Bytes(AtMost.Text);
        if (lower > upper) throw new ArgumentException("The minimum size must not exceed the maximum.");
        if (From.Date > Through.Date) throw new ArgumentException("Choose an end date on or after the start.");
        var extension = folders ? "" : Extension.Text.Trim().TrimStart('.');
        Extension.IsEnabled = AtLeast.IsEnabled = AtMost.IsEnabled = !folders;
        return new(Kind.SelectedIndex <= 0 ? null : folders, extension, lower, upper,
            From.Date is { } start ? new DateTimeOffset(start.Date).ToUnixTimeSeconds() : null,
            Through.Date is { } end ? new DateTimeOffset(end.Date.AddDays(1)).ToUnixTimeSeconds() : null,
            HiddenItems.IsChecked == true);
    }

    private static FileNameHit WindowsHit(SearchResult item)
    {
        var modified = DateTimeOffset.TryParse(item.Modified, out var parsed) ? parsed.ToUnixTimeSeconds() : 0;
        return new(item.Path, item.IsDir, (long)Math.Min(item.Size, long.MaxValue), "Windows", modified);
    }

    private async void Search()
    {
        if (!_initialized || _lifetime.IsCancellationRequested) return;
        _query?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _query = request;
        var token = request.Token;
        var query = Query.Text.Trim();
        var useWindows = WindowsToggle.IsChecked == true;
        try
        {
            Results.ItemsSource = null;
            var filters = Filters();
            FiltersLabel.Text = filters == new NameSearchFilters() ? "Filters" : "Filters on";
            if (query.Length == 0)
            {
                Summary.Text = "Type a name to search indexed locations. Use three or more characters for a substring.";
                return;
            }

            Summary.Text = "Looking for filenames…";
            await Task.Delay(45, token);
            FileNameMatches found;
            string? sourceError = null;
            try { found = await Task.Run(() => _catalog.Find(query, token: token, filters: filters), token); }
            catch (IOException e) when (useWindows)
            {
                sourceError = e.Message;
                found = new([], false, false);
            }
            token.ThrowIfCancellationRequested();
            var matches = found.Items.ToList();
            Results.ItemsSource = matches;
            var scope = sourceError is not null ? "  ·  Local index unavailable" : found.PrefixOnly ? "  ·  SumaFile prefixes" : "";
            var limited = found.Limited;
            Summary.Text = CountText() + (useWindows ? "  ·  Checking Windows…" : "");
            if (!useWindows) return;
            try
            {
                var options = new SearchOptions
                {
                    Query = query, MaxResults = 1000, IncludeHidden = filters.IncludeHidden,
                    FileTypes = filters.Extension.Length > 0 ? [filters.Extension] : null,
                    MinSize = (ulong?)filters.Minimum, MaxSize = (ulong?)filters.Maximum,
                };
                using var provider = CancellationTokenSource.CreateLinkedTokenSource(token);
                provider.CancelAfter(TimeSpan.FromSeconds(5));
                SearchResult[] extra;
                try { extra = await WindowsSearchService.SearchFileNamesAsync(query, options, provider.Token).WaitAsync(provider.Token); }
                catch (IndexSearchUnavailableException)
                {
                    // The service can be starting up when the first query arrives.
                    await Task.Delay(180, provider.Token);
                    extra = await WindowsSearchService.SearchFileNamesAsync(query, options, provider.Token).WaitAsync(provider.Token);
                }
                token.ThrowIfCancellationRequested();
                var seen = matches.Select(hit => hit.Path).ToHashSet(StringComparer.Ordinal);
                var selected = Choice;
                var more = extra.Where(item => seen.Add(item.Path)).Select(WindowsHit).Where(filters.Accepts).Take(251).ToList();
                limited |= options.Coverage?.Limited == true || more.Count > 250;
                if (more.Count > 0)
                {
                    matches = [.. matches, .. more.Take(250)];
                    Results.ItemsSource = matches;
                    Results.SelectedItem = selected;
                }
                Summary.Text = CountText();
            }
            catch (Exception e) when (e is IndexSearchUnavailableException or TimeoutException or OperationCanceledException)
            {
                if (!token.IsCancellationRequested) Summary.Text = CountText() + "  ·  Windows index unavailable";
            }

            string CountText() => $"{matches.Count:N0} {(matches.Count == 1 ? "match" : "matches")}{scope}"
                + (limited ? "  ·  More may match. Refine the name." : "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) { if (!token.IsCancellationRequested) Summary.Text = e.Message; }
        finally { if (_query == request) _query = null; }
    }

    private async Task ListLocationsAsync()
    {
        var selected = Location?.Path;
        var (entries, bytes) = await Task.Run(() => (_catalog.Locations(), _catalog.DiskBytes));
        _locations = entries;
        if (_lifetime.IsCancellationRequested) return;
        SetLocationCaptions(_locations.Count == 0 ? -1
            : Math.Max(0, _locations.ToList().FindIndex(loc => loc.Path == selected)));
        ShowLocation();
        Sources.Header = _locations.Count == 0 ? "SumaFile index  ·  Add a folder or drive"
            : $"Indexed locations  ·  {_locations.Sum(location => location.Entries):N0} names  ·  {EntryPresentation.FormatCompactFileSize(bytes)} on disk";
        UpdateState();
    }

    private IndexedLocation? Location => Locations.SelectedIndex is var i && i >= 0 && i < _locations.Count ? _locations[i] : null;

    private void OnLocation(object sender, SelectionChangedEventArgs e)
    {
        if (_initialized && !_updatingCaptions) ShowLocation();
    }

    private void ShowLocation()
    {
        ToolTipService.SetToolTip(Locations, Location?.Path);
        AutomationProperties.SetHelpText(Locations, Location?.Path ?? "");
        Live.IsChecked = Location?.Live == true;
        Exclusions.Text = Location?.Exclusions ?? "";
        IndexStatus.Text = Location is { } loc
            ? $"Updated {loc.Scanned.LocalDateTime:g}" +
              (loc.Inaccessible > 0 ? $"  ·  {loc.Inaccessible:N0} folders could not be read" : "") +
              (loc.Live ? "  ·  " + (_monitor.Status ?? "Live updates on") : "  ·  Refresh to apply exclusions or file changes.")
            : "Set exclusions and live updates before adding a location.";
        UpdateState();
    }

    private void UpdateState()
    {
        Add.IsEnabled = Locations.IsEnabled = Live.IsEnabled = Exclusions.IsEnabled = _scan is null;
        RefreshIndex.IsEnabled = Remove.IsEnabled = _scan is null && Location is not null;
        Stop.Visibility = _scan is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        await _uiActions.RunAsync("Add indexed location", async () =>
        {
            if (await _choose() is { Length: > 0 } path) await ScanAsync(path);
        });
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (Location is { } location)
            await _uiActions.RunAsync("Refresh index", () => ScanAsync(location.Path));
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (Location is { } location)
            await _uiActions.RunAsync("Remove indexed location", () => ScanAsync(location.Path, remove: true));
    }

    private void OnStop(object sender, RoutedEventArgs e) => _scan?.Cancel();

    private async Task ScanAsync(string path, bool remove = false, bool updateLive = false)
    {
        if (_scan is not null || _lifetime.IsCancellationRequested) return;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _scan = cancellation;
        try
        {
            UpdateState();
            IndexStatus.Text = remove ? "Removing this index…" : $"Indexing {path}…";
            var progress = new Progress<IndexProgress>(p =>
            {
                if (_scan == cancellation && !cancellation.IsCancellationRequested) IndexStatus.Text = p.Finalizing
                    ? $"Building the search index for {p.Entries:N0} names…"
                    : $"{p.Entries:N0} names  ·  {p.Skipped:N0} skipped";
            });
            var live = Live.IsChecked == true;
            var pendingPatterns = Exclusions.Text;
            var patterns = pendingPatterns.Trim();
            if (remove) await _monitor.RemoveAsync(path, cancellation.Token);
            else if (updateLive) await _monitor.SetLiveAsync(path, live, cancellation.Token);
            else await _monitor.RefreshAsync(path, progress, cancellation.Token, live, patterns);
            if (_lifetime.IsCancellationRequested) return;
            await ListLocationsAsync();
            if (_lifetime.IsCancellationRequested) return;
            if (!remove) Locations.SelectedIndex = _locations.ToList().FindIndex(l => PathRules.PathsEqual(l.Path, path));
            if (updateLive && Location is { } location && PathRules.PathsEqual(path, location.Path))
                Exclusions.Text = pendingPatterns;
            Search();
        }
        catch (OperationCanceledException)
        {
            if (!_lifetime.IsCancellationRequested) IndexStatus.Text = "Stopped. Kept the previous index.";
        }
        finally
        {
            _scan = null;
            if (!_lifetime.IsCancellationRequested)
            {
                if (Location is not null && updateLive) Live.IsChecked = Location.Live;
                UpdateState();
            }
        }
    }
}

public sealed partial class MainWindow
{
    private readonly FileNameCatalog _nameCatalog = new();
    private FileNameMonitor? _nameMonitor;
    private FileNameMonitor NameMonitor => _nameMonitor ??= new(_nameCatalog);

    private Task SearchEverywhereAsync() => FindEverywhereAsync("");

    private async Task FindEverywhereAsync(string initial, XamlRoot? root = null,
        Func<Task<string?>>? choose = null, bool showLocations = false)
    {
        if (_workspace is not { } workspace) return;
        var dialog = new SearchEverywhereDialog(root ?? Content.XamlRoot, _nameCatalog, NameMonitor,
            choose ?? (() => PickFolderAsync(workspace.Active.Path)), initial, showLocations);
        var result = await DialogHost.ShowAsync(dialog);
        if (dialog.Choice is not { } selected || _workspace != workspace) return;
        if (dialog.OpenChoice)
        {
            await workspace.OpenEntryAsync(new FileEntry { Name = selected.Name, Path = selected.Path, IsDir = selected.IsFolder });
            return;
        }
        if (result != ContentDialogResult.Primary) return;
        var pane = workspace.ActivePane;
        ClearSearchState();
        workspace.SetFilterQuery(pane, "");
        await workspace.NavigatePaneAsync(pane, selected.Location);
        if (!PathRules.PathsEqual(workspace.Pane(pane).Path, selected.Location)) return;
        await RevealListedPathAsync(workspace, pane, selected.Path);
    }
}
