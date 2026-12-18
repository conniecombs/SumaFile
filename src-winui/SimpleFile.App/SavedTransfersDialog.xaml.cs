using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed record SavedTransferPath(string Source, string Target, string SourceLabel, string TargetLabel, bool Full)
{
    public TextWrapping Wrapping => Full ? TextWrapping.Wrap : TextWrapping.NoWrap;
}

public sealed partial class SavedTransfersDialog : ContentDialog
{
    private const int PageSize = 50;
    private readonly TransferQueueStore _store;
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private TransferItemRequest[] _page = [];
    private int _offset, _generation;
    private bool _confirm;
    internal SavedTransfer? Chosen => Jobs.SelectedItem as SavedTransfer;
    internal bool CompareOnly { get; private set; }

    internal SavedTransfersDialog(XamlRoot root, TransferQueueStore store, IReadOnlyList<SavedTransfer> available,
        Guid? selected = null, int unreadable = 0)
    {
        InitializeComponent();
        XamlRoot = root;
        CompareFiles.Click += (_, _) => { CompareOnly = true; Hide(); };
        _store = store;
        Jobs.ItemsSource = available;
        if (unreadable != 0)
        {
            Warning.Text = UnreadableMessage(unreadable);
            Warning.Visibility = Visibility.Visible;
        }
        if (available.Count == 0)
        {
            Jobs.Visibility = Toolbar.Visibility = Paths.Visibility = Visibility.Collapsed;
            Hint.Text = unreadable > 0 ? "No other saved jobs are available." : "No unfinished copies or moves from an earlier session.";
            PrimaryButtonText = SecondaryButtonText = "";
        }
        Adapt(root);
        Jobs.SelectionChanged += async (_, _) => { _offset = 0; await PageAsync(); };
        Previous.Click += async (_, _) => { _offset = Math.Max(0, _offset - PageSize); await PageAsync(); };
        Next.Click += async (_, _) => { _offset += PageSize; await PageAsync(); };
        SecondaryButtonClick += (_, args) =>
        {
            if (_confirm) return;
            args.Cancel = true;
            _confirm = true;
            SecondaryButtonText = "Forget job";
            Caption.Text = "Forget this job? The files will stay in place.";
            IsPrimaryButtonEnabled = false;
        };
        Opened += (_, _) =>
        {
            root.Changed += OnRootSize;
            if (Chosen is { } choice) Jobs.ScrollIntoView(choice);
        };
        Closed += (_, _) =>
        {
            root.Changed -= OnRootSize;
            _generation++;
        };
        if (available.Count == 0) return;
        Jobs.SelectedItem = selected is null ? available[0] : available.FirstOrDefault(job => job.Id == selected);
        if (Chosen is null)
        {
            Hint.Text = "That job is no longer available. Select another transfer to review its paths.";
            Toolbar.Visibility = Visibility.Collapsed;
        }
    }

    internal static string UnreadableMessage(int count) => count == 1
        ? "One saved transfer could not be read. Its queue record was kept."
        : $"{count:N0} saved transfers could not be read. Their queue records were kept.";

    private void OnRootSize(XamlRoot root, XamlRootChangedEventArgs args) => Adapt(root);

    private void Adapt(XamlRoot root)
    {
        var width = Math.Clamp(root.Size.Width - 140, 330, 732);
        var changed = Body.Width != width;
        Body.Width = width;
        if (Jobs.Visibility == Visibility.Collapsed) return;
        Body.Height = Math.Clamp(root.Size.Height - 220, 270, 510);
        Jump.Visibility = width >= 490 ? Visibility.Visible : Visibility.Collapsed;
        if (changed && _page.Length != 0) ShowPaths();
    }

    private void OnJobChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is TextBlock label && args.NewValue is SavedTransfer job)
            label.Text = PathCaptionView.Fit(job.Route, label.ActualWidth, label.FontSize);
    }

    private void OnJobSize(object sender, SizeChangedEventArgs args)
    {
        if (sender is TextBlock { DataContext: SavedTransfer job } label && args.PreviousSize.Width != args.NewSize.Width)
            label.Text = PathCaptionView.Fit(job.Route, args.NewSize.Width, label.FontSize);
    }

    private void OnFullPaths(object sender, RoutedEventArgs args)
    {
        if (_page.Length != 0) ShowPaths();
    }

    private void ShowPaths()
    {
        var full = FullPaths.IsChecked == true;
        var width = Math.Max(80, Body.Width - 100);
        var measure = PathCaptionView.Measure(Paths.FontSize);
        Paths.ItemsSource = _page.Select(item =>
        {
            var (from, to) = full ? (item.Source, item.Destination)
                : PathCaption.Pair(item.Source, item.Destination, width, width, measure);
            return new SavedTransferPath(item.Source, item.Destination, from, to, full);
        }).ToArray();
    }

    private async void OnGo(object sender, RoutedEventArgs args) => await JumpAsync();

    private async void OnPageKey(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Enter) return;
        args.Handled = true;
        await JumpAsync();
    }

    private async Task JumpAsync()
    {
        if (Chosen is not { } job || !Go.IsEnabled) return;
        if (!int.TryParse(PageNumber.Text, out var page) || page < 1 || page > (job.Count + PageSize - 1) / PageSize)
        {
            PageNumber.Text = (_offset / PageSize + 1).ToString();
            PageNumber.SelectAll();
            return;
        }
        _offset = (page - 1) * PageSize;
        await PageAsync();
    }

    private async Task PageAsync()
    {
        var generation = ++_generation;
        _confirm = false;
        SecondaryButtonText = "Forget";
        Paths.ItemsSource = null;
        _page = [];
        Go.IsEnabled = Previous.IsEnabled = Next.IsEnabled = IsPrimaryButtonEnabled = IsSecondaryButtonEnabled = false;
        CompareFiles.Visibility = Visibility.Collapsed;
        Toolbar.Visibility = Chosen is null ? Visibility.Collapsed : Visibility.Visible;
        if (Chosen is not { } entry) return;
        PrimaryButtonText = entry.CanResume ? "Resume selected" : "";
        var count = Jobs.Items.Count == 1 ? "One saved transfer." : $"{Jobs.Items.Count:N0} saved transfers.";
        Hint.Text = !entry.CanResume
            ? "The previous result is unknown. Compare both folders before starting again. Forget removes only the saved entry."
            : entry.Move
            ? count + " A move removes the source after transfer. Check both paths."
            : count + " Existing files are checked again before copying.";
        Caption.Text = "Reading saved paths…";
        Paging.Visibility = entry.Count > PageSize ? Visibility.Visible : Visibility.Collapsed;
        var start = _offset;
        PageNumber.Text = (start / PageSize + 1).ToString();
        PageCount.Text = $"of {(entry.Count + PageSize - 1) / PageSize:N0}";
        // Rapid re-selection of the same job must not compete with this
        // dialog's previous read for the job's exclusive lease.
        await _readGate.WaitAsync();
        try
        {
            if (generation != _generation) return;
            var items = await Task.Run(() =>
            {
                using var ticket = _store.Claim(entry.Id, entry);
                return ticket.ReadItems(start, PageSize);
            });
            if (generation != _generation) return;
            _page = items;
            Caption.Text = entry.Count == 1 ? "1 item" : $"{start + 1:N0}–{start + items.Length:N0} of {entry.Count:N0} items";
            ShowPaths();
            Previous.IsEnabled = start > 0;
            Next.IsEnabled = start + items.Length < entry.Count;
            if (entry.LegacyResult && items.Length > 0) CompareFiles.Visibility = Visibility.Visible;
            IsPrimaryButtonEnabled = entry.CanResume && items.Length > 0;
            IsSecondaryButtonEnabled = items.Length > 0;
        }
        catch (Exception e)
        {
            if (generation == _generation)
            {
                Caption.Text = $"Could not open this job. {e.Message}";
                Previous.IsEnabled = start > 0;
            }
        }
        finally
        {
            _readGate.Release();
            if (generation == _generation) Go.IsEnabled = true;
        }
    }
}
