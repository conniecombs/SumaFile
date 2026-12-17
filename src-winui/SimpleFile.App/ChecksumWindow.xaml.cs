using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;

namespace SimpleFile.App;

public sealed partial class ChecksumWindow : Window
{
    private readonly string _folder;
    private readonly string[] _input;
    private readonly Func<string, Task> _saved;
    private CancellationTokenSource? _work;
    private CancellationTokenSource? _filter;
    private bool _live;
    internal ChecksumResult? Report { get; private set; }
    private bool Creating => CreateMode.IsChecked == true;
    private ChecksumAlgorithm SelectedAlgorithm => Algorithm.SelectedIndex == 1 ? ChecksumAlgorithm.Sha512 : ChecksumAlgorithm.Sha256;

    internal ChecksumWindow(string folder, string[] paths, Func<string, Task> saved)
    {
        _input = paths;
        _folder = folder;
        _saved = saved;
        InitializeComponent();
        SecondaryWindowChrome.Apply(this, "Checksums", 880, 680, cancel: CancelOrClose, primary: RunIfReady);
        SecondaryWindowChrome.ApplyMinimum(this, 640, 510);
        Closed += (_, _) =>
        {
            _live = false;
            _work?.Cancel();
            _filter?.Cancel();
        };
        var verify = paths.Length == 1 && ChecksumFormat.IsManifest(paths[0]);
        CreateMode.IsEnabled = paths.Length > 0;
        if (verify) ManifestPath.Text = paths[0];
        OutputName.Text = paths.Length == 1 && !verify ? Path.GetFileName(paths[0]) + ".sha256" : "Checksums.sha256";
        if (verify || paths.Length == 0) VerifyMode.IsChecked = true;
        else CreateMode.IsChecked = true;
        _live = true;
        SetMode();
    }

    private void OnMode(object sender, RoutedEventArgs e)
    {
        if (_live) SetMode();
    }

    private void SetMode()
    {
        CreateOptions.Visibility = Creating ? Visibility.Visible : Visibility.Collapsed;
        VerifyOptions.Visibility = Creating ? Visibility.Collapsed : Visibility.Visible;
        Scope.Text = Creating ? $"{_input.Length:N0} selected  ·  {_folder}" : "Check each listed file against its recorded digest";
        ToolTipService.SetToolTip(Scope, Scope.Text);
        Run.Content = Creating ? "Create list" : "Verify";
        Reset();
    }

    private void OnAlgorithm(object sender, SelectionChangedEventArgs e)
    {
        if (!_live) return;
        try { OutputName.Text = ChecksumFormat.OutputName(OutputName.Text, SelectedAlgorithm); }
        catch (InvalidDataException) { }
        Reset();
    }

    private void OnInput(object sender, TextChangedEventArgs e)
    {
        if (!_live || _work is not null) return;
        if (ReferenceEquals(sender, Creating ? OutputName : ManifestPath)) Reset();
    }

    private void OnInventory(object sender, RoutedEventArgs e) => Reset();

    private void Reset()
    {
        _filter?.Cancel();
        Report = null;
        Results.ItemsSource = null;
        Details.Text = "";
        Search.Text = "";
        Problems.IsChecked = false;
        Export.IsEnabled = false;
        CopyHash.IsEnabled = false;
        Problems.IsEnabled = Search.IsEnabled = false;
        Summary.Text = "Ready";
        Empty.Text = Creating ? "Results will appear here as a complete list" : "Select Verify to check the listed files";
        Empty.Visibility = Visibility.Visible;
        if (Creating)
        {
            Run.IsEnabled = false;
            try
            {
                var file = ChecksumFormat.OutputName(OutputName.Text, SelectedAlgorithm);
                Hint.Text = $"Creates {file} for regular files, including subfolders. Any unreadable item prevents saving.";
                Run.IsEnabled = _input.Length != 0;
            }
            catch (InvalidDataException e) { Hint.Text = e.Message; }
        }
        else
        {
            Hint.Text = "Paths are relative to the checksum file. Links and online-only items are excluded. Use a list from a trusted source.";
            Run.IsEnabled = ChecksumFormat.IsManifest(ManifestPath.Text) && Path.IsPathFullyQualified(ManifestPath.Text);
        }
    }

    private async void OnBrowse(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add(".sha256");
            picker.FileTypeFilter.Add(".sha512");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFileAsync() is { } file && _live) ManifestPath.Text = file.Path;
        }
        catch (Exception error) { if (_live) Details.Text = error.Message; }
    }

    private void EnableInputs(bool enabled)
    {
        CreateMode.IsEnabled = enabled && _input.Length != 0;
        VerifyMode.IsEnabled = Algorithm.IsEnabled = OutputName.IsEnabled = enabled;
        ManifestPath.IsEnabled = Browse.IsEnabled = Unlisted.IsEnabled = Run.IsEnabled = enabled;
    }

    private void OnRun(object sender, RoutedEventArgs e) => RunIfReady();
    private async void RunIfReady()
    {
        if (!_live || _work is not null || !Run.IsEnabled) return;
        Reset();
        if (!Run.IsEnabled) return;
        using var work = new CancellationTokenSource();
        _work = work;
        var creating = Creating;
        EnableInputs(false);
        Dismiss.Content = "Cancel";
        ProgressLine.Visibility = Visibility.Visible;
        ProgressLine.IsIndeterminate = true;
        Summary.Text = "Preparing…";
        Empty.Text = "Checking files…";
        var progress = new Progress<ChecksumProgress>(p =>
        {
            if (!_live || !ReferenceEquals(work, _work) || Report is not null) return;
            Summary.Text = p.Total > 0 ? $"{p.Phase}  ·  {p.Completed:N0} of {p.Total:N0}" : $"{p.Phase}  ·  {p.Completed:N0}";
            ProgressLine.IsIndeterminate = p.Total == 0;
            if (p.Total > 0) ProgressLine.Value = 100.0 * p.Completed / p.Total;
            Details.Text = $"{EntryPresentation.FormatFileSize((ulong)p.Bytes)} read  ·  {ArchiveReview.DisplayName(p.Name)}";
        });
        try
        {
            var report = creating
                ? await ChecksumManifest.CreateAsync(_folder, _input, OutputName.Text, SelectedAlgorithm, progress, work.Token)
                : await ChecksumManifest.VerifyAsync(ManifestPath.Text, Unlisted.IsChecked == true, progress, work.Token);
            if (!_live) return;
            Report = report;
            Summary.Text = report.Summary;
            ToolTipService.SetToolTip(Summary, Summary.Text);
            Details.Text = report.Manifest;
            Export.IsEnabled = Search.IsEnabled = true;
            Problems.IsEnabled = report.Problems != 0;
            Problems.IsChecked = report.Problems != 0;
            FilterRows();
            if (creating && report.Success)
            {
                ManifestPath.Text = report.Manifest;
                try { await _saved(report.Manifest); }
                catch (Exception e) { if (_live) Details.Text = $"Saved the checksum list. Refresh failed. {e.Message}"; }
            }
        }
        catch (OperationCanceledException)
        {
            if (_live) { Summary.Text = "Cancelled"; Empty.Text = "The check was cancelled"; Details.Text = ""; }
        }
        catch (Exception error)
        {
            if (_live)
            {
                Summary.Text = creating ? "Could not save the list" : "Could not verify the list";
                Empty.Text = "Check the details below";
                Details.Text = error.Message;
            }
        }
        finally
        {
            _work = null;
            if (_live)
            {
                EnableInputs(true);
                Dismiss.Content = "Close";
                ProgressLine.Visibility = Visibility.Collapsed;
                ProgressLine.IsIndeterminate = false;
            }
        }
    }

    private void OnSearch(object sender, TextChangedEventArgs e) => FilterRows(delay: true);
    private void OnFilter(object sender, RoutedEventArgs e) => FilterRows();

    private async void FilterRows(bool delay = false)
    {
        if (!_live || Report is not { } report) return;
        _filter?.Cancel();
        using var cts = new CancellationTokenSource();
        _filter = cts;
        try
        {
            if (delay) await Task.Delay(120, cts.Token);
            var text = Search.Text.Trim();
            var problems = Problems.IsChecked == true;
            var items = await Task.Run(() => report.Items.Where(row =>
            {
                cts.Token.ThrowIfCancellationRequested();
                return (!problems || row.Problem) && (text.Length == 0 || row.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                    || row.Label.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                    row.Actual?.Contains(text, StringComparison.OrdinalIgnoreCase) == true);
            }).ToArray(), cts.Token);
            if (!_live || cts.IsCancellationRequested) return;
            Results.ItemsSource = items;
            Empty.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Empty.Text = "No matching paths";
            if (items.Length != 0) Results.SelectedIndex = 0;
            else Details.Text = "";
        }
        catch (OperationCanceledException) { }
        catch (Exception e) { if (_live) Details.Text = e.Message; }
        finally { if (ReferenceEquals(cts, _filter)) _filter = null; }
    }

    private void OnSelection(object sender, SelectionChangedEventArgs e)
    {
        if (!_live) return;
        var row = Results.SelectedItem as ChecksumItem;
        CopyHash.IsEnabled = row?.Actual is not null;
        if (row is null) return;
        Details.Text = row.Reason is not null ? $"{row.Display}\n{row.Reason}"
            : row.Status == ChecksumStatus.Changed ? $"Expected  {row.Expected}\nActual    {row.Actual}"
            : $"{row.Display}\n{row.Actual}";
        ToolTipService.SetToolTip(Details, Details.Text);
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (Results.SelectedItem is not ChecksumItem { Actual: { } hash }) return;
        try
        {
            var data = new DataPackage();
            data.SetText(hash);
            Clipboard.SetContent(data);
        }
        catch (Exception error) { Details.Text = error.Message; }
    }

    private async void OnExport(object sender, RoutedEventArgs e)
    {
        if (Report is not { } report || _work is not null) return;
        using var work = new CancellationTokenSource();
        _work = work;
        EnableInputs(false);
        Export.IsEnabled = false;
        Dismiss.Content = "Cancel";
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFolderAsync() is not { } folder || !_live) return;
            var path = await report.ExportAsync(folder.Path, work.Token);
            if (_live) Details.Text = $"Report saved to {path}";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { if (_live) Details.Text = error.Message; }
        finally
        {
            _work = null;
            if (_live)
            {
                EnableInputs(true);
                Export.IsEnabled = true;
                Dismiss.Content = "Close";
            }
        }
    }

    private void OnDismiss(object sender, RoutedEventArgs e) => CancelOrClose();
    private void CancelOrClose()
    {
        if (_work is not null) _work.Cancel();
        else Close();
    }
}
