using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.Storage.Pickers;

namespace SimpleFile.App;

public sealed partial class FilePartsWindow : Window
{
    private readonly Func<FilePartsResult, Task> _saved;
    private readonly Func<string, bool, Task> _reveal;
    private CancellationTokenSource? _preview;
    private CancellationTokenSource? _work;
    private FilePartsPlan? _plan;
    private FilePartsDestination? _target;
    private bool _live, _requestClose;
    internal FilePartsResult? Result { get; private set; }
    private bool Split => Mode.SelectedIndex == 0;
    private bool Check => Mode.SelectedIndex == 2;

    internal FilePartsWindow(string path, string folder, Func<FilePartsResult, Task> saved,
        Func<string, bool, Task> reveal)
    {
        _saved = saved;
        _reveal = reveal;
        InitializeComponent();
        SecondaryWindowChrome.Apply(this, "Split or join files", 780, 660, cancel: CancelOrClose, primary: RunIfReady);
        SecondaryWindowChrome.ApplyMinimum(this, 600, 480);
        SourcePath.Text = path;
        Mode.SelectedIndex = FilePartsPlan.Stem(Path.GetFileName(path)) is not null ? 1 : 0;
        Folder.Text = Path.GetDirectoryName(path) ?? (Path.IsPathFullyQualified(folder) ? folder : "");
        SetMode();
        _live = true;
        Preview();
        AppWindow.Closing += (_, args) =>
        {
            if (_work is null) return;
            args.Cancel = true;
            RequestClose();
        };
        Closed += (_, _) =>
        {
            _live = false;
            _preview?.Cancel();
            _work?.Cancel();
        };
    }

    internal void RequestClose()
    {
        _requestClose = true;
        CancelOrClose();
    }

    private void CancelOrClose()
    {
        if (_work is null) { Close(); return; }
        _work.Cancel();
        Dismiss.IsEnabled = false;
        Status.Text = "Stopping and cleaning up…";
    }

    private void DismissClicked(object sender, RoutedEventArgs args) => CancelOrClose();
    private void Confirmed(object sender, RoutedEventArgs args) => EnableRun();
    private void RunClicked(object sender, RoutedEventArgs args) => RunIfReady();
    private void RefreshPreview(object sender, RoutedEventArgs args) => Preview();
    private void Edited(object sender, TextChangedEventArgs args) => Preview();
    private void UnitChanged(object sender, SelectionChangedEventArgs args) => Preview();

    private void SetMode()
    {
        SplitOptions.Visibility = Split ? Visibility.Visible : Visibility.Collapsed;
        Destination.Visibility = Check ? Visibility.Collapsed : Visibility.Visible;
        Expected.Visibility = Split ? Visibility.Collapsed : Visibility.Visible;
        SourcePath.Header = Split ? "File to split" : "Numbered part or .sfparts.json manifest";
        OutputName.Header = Split ? "New folder name" : "New file name";
        Run.Content = Split ? "Split" : Check ? "Check" : "Join";
        SuggestName();
    }

    private void ChangeMode(object sender, SelectionChangedEventArgs args)
    {
        if (!_live) return;
        SetMode();
        Preview();
    }

    private void SuggestName()
    {
        var name = Path.GetFileName(SourcePath.Text);
        OutputName.Text = name.Length == 0 ? "" : Split ? name + ".parts" : FilePartsPlan.Stem(name) ?? "";
    }

    private void SourceChanged(object sender, TextChangedEventArgs args)
    {
        if (!_live) return;
        SuggestName();
        Preview();
    }

    private async void BrowseSource(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FileOpenPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFileAsync() is { } item && _live && _work is null)
            {
                if (string.IsNullOrWhiteSpace(Folder.Text)) Folder.Text = Path.GetDirectoryName(item.Path) ?? "";
                SourcePath.Text = item.Path;
            }
        }
        catch (Exception error) { if (_live) Status.Text = error.Message; }
    }

    private async void BrowseFolder(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            if (await picker.PickSingleFolderAsync() is { } folder && _live && _work is null) Folder.Text = folder.Path;
        }
        catch (Exception error) { if (_live) Status.Text = error.Message; }
    }

    private async void ShowOutput(object sender, RoutedEventArgs args)
    {
        if (!_live || _work is not null || Result?.Output is not { } path || !Reveal.IsEnabled) return;
        Reveal.IsEnabled = false;
        try { await _reveal(path, Split); }
        catch (Exception error)
        {
            if (_live && Result?.Output == path) Status.Text = $"Saved. Couldn’t open the folder. {error.Message}";
        }
        finally { if (_live) Reveal.IsEnabled = true; }
    }

    private void EnableRun() => Run.IsEnabled = _plan is not null && _work is null && _preview is null
        && (Check || _target is not null) && (Accept.Visibility != Visibility.Visible || Accept.IsChecked == true);

    private long PartBytes()
    {
        long unit = 1L << (10 * (Unit.SelectedIndex + 1));
        if (!long.TryParse(PartSize.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value < 1 || value > long.MaxValue / unit)
            throw new InvalidDataException("Enter a positive whole number for the part size.");
        return unit * value;
    }

    private static string Size(long bytes) => EntryPresentation.FormatFileSize((ulong)bytes);

    private async void Preview()
    {
        if (!_live || _work is not null) return;
        _preview?.Cancel();
        using var refresh = new CancellationTokenSource();
        _preview = refresh;
        Run.IsEnabled = false;
        Accept.Visibility = Digest.Visibility = Reveal.Visibility = Visibility.Collapsed;
        Run.Visibility = Visibility.Visible;
        Accept.IsChecked = false;
        _plan = null;
        _target = null;
        Result = null;
        Summary.Text = "Reading file details…";
        Details.Text = "";
        Status.Text = Check ? "Read only" : "Only new names can be used.";
        try
        {
            var token = refresh.Token;
            await Task.Delay(180, token);
            var path = SourcePath.Text;
            if (string.IsNullOrWhiteSpace(path))
                throw new InvalidDataException(Split ? "Choose a file to split." : "Choose a numbered part or its manifest.");
            bool split = Split;
            var bytes = split ? PartBytes() : 0;
            var plan = await PathProbe.Shared.RunAsync(path, ct =>
                Task.FromResult(split ? FilePartsPlan.Split(path, bytes) : FilePartsPlan.Inspect(path, ct)),
                TimeSpan.FromSeconds(25), token);
            token.ThrowIfCancellationRequested();
            var count = plan.Count;
            var last = count == 1 ? "" : $"  …  {plan.PartName(count - 1)}";
            Summary.Text = $"{Size(plan.Length)}   ·   {count:N0} {(count == 1 ? "part" : "parts")}   ·   Last part {Size(plan.SizeAt(count - 1))}";
            Details.Text = $"{plan.PartName(0)}{last}\n";
            var expected = Expected.Text.Trim();
            if (split)
                Details.Text += "Each part will be checked before the new folder appears. Only the file contents are split.";
            else
            {
                if (expected != "" && !FilePartsPlan.IsDigest(expected))
                    throw new InvalidDataException("Enter a 64-digit SHA-256 or leave it blank.");
                if (plan.Digest is { } digest)
                {
                    if (expected != "" && !digest.Equals(expected, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("The supplied hash differs from the manifest.");
                    Details.Text += "The manifest records a SHA-256 for each part and the original file.";
                    Digest.Text = digest;
                    Digest.Visibility = Visibility.Visible;
                }
                else if (expected != "") Details.Text += "The combined file will be checked against your SHA-256.";
                else
                {
                    Details.Text += "No manifest. A missing final part or damaged data cannot be detected from numbering alone.";
                    if (!Check)
                    {
                        Accept.Content = $"I expect exactly {count:N0} {(count == 1 ? "part" : "parts")}";
                        Accept.Visibility = Visibility.Visible;
                    }
                }
            }
            if (!Check)
            {
                var parent = Folder.Text;
                var name = OutputName.Text;
                var target = await PathProbe.Shared.ReadAsync(parent,
                    () => FilePartsDestination.Prepare(parent, name), TimeSpan.FromSeconds(12), token);
                token.ThrowIfCancellationRequested();
                if (target.Available is { } free)
                {
                    if (free < plan.Length) throw new IOException($"Only {Size(free)} available. Choose another location.");
                    Status.Text = $"{Size(free)} free   ·   No files will be replaced.";
                }
                _target = target;
            }
            _plan = plan;
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested) { }
        catch (Exception error)
        {
            if (_preview == refresh && _live)
            {
                Summary.Text = "Check your choices";
                Details.Text = error.Message;
            }
        }
        finally
        {
            if (_preview == refresh && _live)
            {
                _preview = null;
                EnableRun();
            }
        }
    }

    private void SetBusy(bool busy)
    {
        Mode.IsEnabled = Retry.IsEnabled = !busy;
        SourcePath.IsEnabled = SourcePicker.IsEnabled = !busy;
        PartSize.IsEnabled = Unit.IsEnabled = Expected.IsEnabled = !busy;
        Folder.IsEnabled = FolderPickerButton.IsEnabled = OutputName.IsEnabled = !busy;
        Accept.IsEnabled = !busy;
        Run.IsEnabled = false;
        Dismiss.Content = busy ? "Cancel" : "Close";
        Dismiss.IsEnabled = true;
        Meter.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RunIfReady()
    {
        if (!_live || !Run.IsEnabled || _plan is not { } plan || _work is not null) return;
        using var current = new CancellationTokenSource();
        _work = current;
        var accept = Accept.IsChecked == true;
        var target = _target;
        var expected = Split || Expected.Text.Trim().Length == 0 ? null : Expected.Text.Trim();
        var progress = new Progress<FilePartsProgress>(value =>
        {
            if (_live && _work == current && !current.IsCancellationRequested)
            {
                Meter.Value = value.Percent;
                Status.Text = $"{value.Step}   ·   Part {value.Part:N0} of {plan.Count:N0}   ·   {value.Percent:N0}%";
            }
        });
        SetBusy(true);
        Meter.Value = 0;
        Status.Text = "Starting…";
        Result = null;
        try
        {
            var result = await Task.Run(() => new FileParts(plan, progress, current.Token).Run(target, accept, expected));
            if (!_live) return;
            Digest.Text = result.Sha256;
            Digest.Visibility = Visibility.Visible;
            Accept.Visibility = Visibility.Collapsed;
            Summary.Text = plan.Splitting ? "Parts saved and checked" : Check
                ? plan.VerifiedSet || expected is not null ? "All checks passed" : "Combined SHA-256 calculated"
                : "File joined and checked";
            Details.Text = result.Output ?? (plan.VerifiedSet || expected is not null ? "The combined SHA-256 matches."
                : "No manifest or known hash. Compare this value with the original file.");
            Status.Text = $"{Size(plan.Length)}   ·   {plan.Count:N0} {(plan.Count == 1 ? "part" : "parts")}   ·   SHA-256";
            Result = result;
            if (result.Output is not null && !_requestClose)
            {
                try { await _saved(result); }
                catch (Exception error) { if (_live) Status.Text = $"Saved. Refresh failed. {error.Message}"; }
            }
        }
        catch (OperationCanceledException) when (current.IsCancellationRequested)
        {
            if (_live) { Summary.Text = "Cancelled"; Status.Text = "Use Refresh to review the files again."; }
        }
        catch (Exception error)
        {
            if (_live)
            {
                Summary.Text = Check ? "Check failed" : "No output published";
                Details.Text = error.Message;
                Status.Text = "Use Refresh to review the files again.";
            }
        }
        finally
        {
            _work = null;
            _plan = null;
            if (_live)
            {
                if (_requestClose) Close();
                else
                {
                    SetBusy(false);
                    if (Result?.Output is not null)
                    {
                        Reveal.Content = plan.Splitting ? "Open folder" : "Show in folder";
                        Run.Visibility = Visibility.Collapsed;
                        Reveal.Visibility = Visibility.Visible;
                    }
                }
            }
        }
    }
}
