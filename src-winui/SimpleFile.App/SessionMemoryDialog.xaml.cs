using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed class SessionMemoryRow
{
    private readonly SessionCacheStats _stats;
    public Visibility Narrow { get; }
    public Visibility Wide { get; }

    internal SessionMemoryRow(SessionCacheStats stats, bool narrow)
    {
        _stats = stats;
        Narrow = narrow ? Visibility.Visible : Visibility.Collapsed;
        Wide = narrow ? Visibility.Collapsed : Visibility.Visible;
    }

    public string Name => _stats.Name switch
    {
        "images" => "Image thumbnails",
        "videos" => "Video thumbnails",
        "icons" => "Windows icons",
        "names" => "Filename searches",
        "ordered_views" => "Sorted folders",
        "directory_listings" => "Folder listings",
        "subdirectories" => "Folder tree",
        "entry_info" => "File details",
        "file_metadata" => "File properties",
        "image_metadata" => "Image properties",
        "folder_metrics" => "Folder totals",
        "thumbnails" => "Encoded thumbnails",
        _ => _stats.Name,
    };
    public string BytesText => $"{Size(_stats.EstimatedBytes)} / {Size(_stats.MaxBytes)}";
    public string Count => $"{_stats.Count:N0} / {_stats.MaxEntries:N0}";
    public string HitRate => _stats.Hits + _stats.Misses == 0 ? "—" : $"{(double)_stats.Hits / (_stats.Hits + _stats.Misses):P0}";
    public string Evictions => $"{_stats.Evictions:N0}";
    public string Bypasses => $"{_stats.Bypasses:N0}";
    public string Description => $"{BytesText}  ·  {Count} entries\n{_stats.Hits:N0} hits  ·  {_stats.Misses:N0} misses  ·  "
        + $"{Evictions} evicted  ·  {Bypasses} bypassed";
    internal static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes:N0} B",
        < SessionCachePolicy.MiB => $"{bytes / 1024d:0.#} KiB",
        _ => $"{bytes / (double)SessionCachePolicy.MiB:0.#} MiB"
    };
}

public sealed partial class SessionMemoryDialog : ContentDialog
{
    private readonly SessionMemory _memory;
    private readonly UiActionRunner _uiActions;
    private bool _closed;
    private bool? _narrow;
    internal SessionSnapshot? Snapshot { get; private set; }
    internal int Refreshes { get; private set; }

    internal SessionMemoryDialog(XamlRoot root, SessionMemory memory)
    {
        _memory = memory;
        _uiActions = new((_, message) => Status.Text = $"Could not update session memory. {message}");
        InitializeComponent();
        XamlRoot = root;
        BudgetChoice.ItemsSource = SessionCachePolicy.Choices.Select(c => char.IsDigit(c[0]) ? $"{c} MiB" : c).ToArray();
        SetBusy(true);
        Adapt();
        Opened += async (_, _) =>
        {
            root.Changed += RootChanged;
            await _uiActions.RunAsync("Memory and performance", () => RefreshAsync());
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _uiActions.Close();
            root.Changed -= RootChanged;
        };
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Adapt();

    private void Adapt()
    {
        Body.Width = Math.Clamp(XamlRoot.Size.Width - 124, 300, 840);
        Body.MaxHeight = Math.Clamp(XamlRoot.Size.Height - 226, 210, 588);
        var narrow = Body.Width < 760;
        if (narrow == _narrow) return;
        _narrow = narrow;
        Headings.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetRow(ClearMemory, narrow ? 1 : 0);
        Grid.SetColumn(ClearMemory, narrow ? 0 : 2);
        Grid.SetRow(RefreshStats, narrow ? 1 : 0);
        Grid.SetColumnSpan(BudgetPanel, narrow ? 3 : 1);
        if (Snapshot is { } snapshot) RenderRows(snapshot);
    }

    private void RenderRows(SessionSnapshot snapshot) =>
        CacheRows.ItemsSource = snapshot.Rows.Select(row => new SessionMemoryRow(row, _narrow == true)).ToArray();

    private void SetBusy(bool busy)
    {
        RefreshStats.IsEnabled = !busy;
        ApplyBudget.IsEnabled = BudgetChoice.IsEnabled = !busy && Snapshot is not null;
        ClearMemory.IsEnabled = !busy && Snapshot is not null;
    }

    private async void OnApply(object sender, RoutedEventArgs e)
    {
        if (BudgetChoice.SelectedIndex >= 0)
            await _uiActions.RunAsync("Save memory budget", () => RefreshAsync(SessionCachePolicy.Choices[BudgetChoice.SelectedIndex]));
    }

    private async void OnClear(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Clear session memory", () => RefreshAsync(clear: true));

    private async void OnRefresh(object sender, RoutedEventArgs e) =>
        await _uiActions.RunAsync("Refresh session memory", () => RefreshAsync());

    private async Task RefreshAsync(string? save = null, bool clear = false)
    {
        SetBusy(true);
        try
        {
            var snapshot = await _memory.UpdateAsync(save, clear);
            if (_closed || snapshot is null) return;
            Snapshot = snapshot;
            BudgetChoice.SelectedIndex = Array.IndexOf(SessionCachePolicy.Choices, snapshot.Choice);
            long used = snapshot.Rows.Sum(row => row.EstimatedBytes);
            long total = snapshot.Rows.Sum(row => row.MaxBytes);
            string action = clear ? "Session cache cleared. " : save is not null ? "Budget saved. " : "";
            Summary.Text = total == 0 ? "Session caching is off"
                : $"{SessionMemoryRow.Size(used)} of {SessionMemoryRow.Size(total)} in use"
                + (snapshot.Low ? $"  ·  Reduced from {snapshot.BudgetMiB} MiB while memory is low" : "");
            MemoryMeter.Value = total == 0 ? 0 : Math.Clamp(100.0 * used / total, 0, 100);
            Status.Text = action + $"Active requests  ·  {snapshot.Thumbnails:N0} thumbnails  ·  {snapshot.Icons:N0} icons";
            RenderRows(snapshot);
            Refreshes++;
        }
        finally { if (!_closed) SetBusy(false); }
    }
}

public sealed partial class MainWindow
{
    private SessionMemory? _sessionMemory;
    private Task ShowMemoryAsync() => ShowMemoryAsync(Content.XamlRoot);
    private async Task ShowMemoryAsync(XamlRoot root)
    {
        if (_sessionMemory is { } memory)
            await DialogHost.ShowAsync(new SessionMemoryDialog(root, memory));
    }
}
