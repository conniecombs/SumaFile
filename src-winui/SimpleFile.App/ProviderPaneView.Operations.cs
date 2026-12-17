using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.PluginHost.Contributions;
using SimpleFile.PluginSdk;
using Windows.ApplicationModel.DataTransfer;

namespace SimpleFile.App;

public sealed partial class ProviderPaneView
{
    private string[] SelectedPaths() => Files.SelectedItems.OfType<ProviderFileRow>().Select(row => row.Entry.Path).ToArray();

    private void OnNew(object sender, RoutedEventArgs e) => _ = EditAsync(false);
    private void OnRename(object sender, RoutedEventArgs e) => _ = EditAsync(true);
    private void OnDelete(object sender, RoutedEventArgs e) => _ = DeleteAsync();
    private void OnCopyPath(object sender, RoutedEventArgs e) => CopyPaths();
    private void OnUpload(object sender, RoutedEventArgs e) => _ = UploadSelectedAsync();
    private void OnDownload(object sender, RoutedEventArgs e) => _ = DownloadAsync(_owner.ProviderLocalFolder, SelectedPaths());
    private void OnRetry(object sender, RoutedEventArgs e)
    {
        if (_retry is { } previous) _ = ConfirmTransferAsync(previous with { Retry = true });
    }

    private void CopyPaths()
    {
        var paths = SelectedPaths();
        if (paths.Length == 0) return;
        try
        {
            var data = new DataPackage();
            data.SetText(string.Join(Environment.NewLine, paths));
            Clipboard.SetContent(data);
            Say($"Copied {paths.Length:N0} server paths.");
        }
        catch (Exception ex) { Say(ex.Message); }
    }

    private Task EditAsync(bool rename) => WorkAsync(async ct =>
    {
        var current = (Files.SelectedItem as ProviderFileRow)?.Entry;
        if (rename && (current is null || Files.SelectedItems.Count != 1)) return;
        var name = new TextBox { Header = _directory.Path, Text = rename ? current!.Name : "", PlaceholderText = "Name" };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = rename ? "Rename on server" : "New folder on server",
            PrimaryButtonText = rename ? "Rename" : "Create",
            CloseButtonText = "Cancel",
            IsPrimaryButtonEnabled = false,
            DefaultButton = ContentDialogButton.Primary,
            Content = name,
        };
        name.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled =
            ProviderDirectory.SingleName(name.Text) && (!rename || name.Text != current!.Name);
        dialog.Opened += (_, _) => { name.Focus(FocusState.Keyboard); name.SelectAll(); };
        if (await DialogHost.ShowAsync(dialog, ct) != ContentDialogResult.Primary) return;
        ct.ThrowIfCancellationRequested();
        if (rename) await Session.RenameAsync(current!.Path, name.Text, ct);
        else await Session.CreateFolderAsync(_directory.Path, name.Text, ct);
        await ReloadAsync(ct);
        if (Files.Items.OfType<ProviderFileRow>().FirstOrDefault(row => row.Entry.Name == name.Text) is { } match)
        {
            Files.SelectedItem = match;
            Files.ScrollIntoView(match);
        }
    });

    private Task DeleteAsync() => WorkAsync(async ct =>
    {
        var paths = SelectedPaths();
        if (paths.Length == 0) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = $"Delete from {Session.Name}?",
            PrimaryButtonText = "Delete permanently",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock
            {
                Text = $"This permanently deletes {paths.Length:N0} selected items on the server. The Windows Recycle Bin cannot restore them.\n\n{Preview(paths)}",
                TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
            },
        };
        if (await DialogHost.ShowAsync(dialog, ct) != ContentDialogResult.Primary) return;
        ct.ThrowIfCancellationRequested();
        try { await Session.DeleteAsync(paths, ct); }
        finally { if (!ct.IsCancellationRequested) await ReloadAsync(ct); }
    });

    private async Task ReloadAsync(CancellationToken ct)
    {
        await _directory.NavigateAsync(_directory.Path, ProviderVisit.Refresh, ct);
        await RenderAsync();
    }

    private static string Preview(IReadOnlyList<string> paths) => string.Join("\n", paths.Take(5))
        + (paths.Count <= 5 ? "" : $"\n+ {paths.Count - 5:N0} more");

    internal Task UploadSelectedAsync() => UploadAsync(_owner.ProviderLocalSelection);

    private Task UploadAsync(string[] sources) =>
        ConfirmTransferAsync(new(true, sources, _directory.Path, PluginFileConflict.Error));

    internal Task DownloadAsync(string destination, string[] sources) =>
        ConfirmTransferAsync(new(false, sources, destination, PluginFileConflict.Error));

    private Task ConfirmTransferAsync(PluginFileTransfer request) => WorkAsync(async ct =>
    {
        if (request.Sources.Count == 0)
        {
            Say(request.Upload ? "Select files in the local pane first." : "Select files on the server first.");
            return;
        }
        if (request.Upload ? request.Sources.Any(path => !IsDisk(path)) : !IsDisk(request.Destination))
        {
            Say("Choose a local folder outside archives and the Recycle Bin.");
            return;
        }
        var direction = request.Upload ? "Upload" : "Download";
        var action = request.Retry ? $"Retry {direction.ToLowerInvariant()}" : direction;
        var choice = new ComboBox
        {
            Header = "When a file exists", HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { "Report a conflict", "Skip it", "Keep both", "Replace it" },
            SelectedIndex = (int)request.Conflict, IsEnabled = !request.Retry,
        };
        var consent = new CheckBox
        {
            Content = new TextBlock
            {
                Text = request.Upload
                    ? "Replace files on the server. This cannot be undone."
                    : "Replace local files. Earlier versions may be permanently deleted if the Recycle Bin is unavailable or disabled.",
                TextWrapping = TextWrapping.Wrap,
            },
        };
        var summary = new StackPanel { Spacing = 10, MaxWidth = 450 };
        summary.Children.Add(new TextBlock
        {
            Text = request.Retry ? "Retry the unfinished items from this transfer." : (request.Sources.Count == 1 ? "1 item from " : $"{request.Sources.Count:N0} items from ") +
                (request.Upload ? "this computer" : Session.Name),
            TextWrapping = TextWrapping.Wrap,
        });
        summary.Children.Add(new ScrollViewer
        {
            MaxHeight = 142,
            Content = new TextBlock { Text = Preview(request.Sources), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
        });
        summary.Children.Add(new TextBlock
        {
            Text = $"To {(request.Upload ? Session.Name : "this computer")}\n{request.Destination}",
            TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        summary.Children.Add(choice);
        summary.Children.Add(consent);
        if (Session.Insecure)
            summary.Children.Add(new TextBlock { Text = "Plain FTP sends files without encryption.", TextWrapping = TextWrapping.Wrap });
        var dialog = new ContentDialog
        {
            Title = action + " files", XamlRoot = XamlRoot, PrimaryButtonText = action, CloseButtonText = "Cancel", Content = summary,
        };
        AutomationProperties.SetName(choice, "When a file exists");
        void Update()
        {
            var replace = choice.SelectedIndex == (int)PluginFileConflict.Replace;
            consent.Visibility = replace ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = choice.SelectedIndex >= 0 && (!replace || consent.IsChecked == true);
        }
        choice.SelectionChanged += (_, _) => { consent.IsChecked = false; Update(); };
        consent.Checked += (_, _) => Update();
        consent.Unchecked += (_, _) => Update();
        Update();
        if (await DialogHost.ShowAsync(dialog, ct) != ContentDialogResult.Primary || !dialog.IsPrimaryButtonEnabled) return;
        ct.ThrowIfCancellationRequested();
        request = request with { Conflict = (PluginFileConflict)choice.SelectedIndex };
        _retry = null;
        Say(action + " in progress…");
        var result = await _owner.RunProviderTransferAsync(this, request, p =>
        {
            if (!_closed && _work?.Token == ct) Say($"{p.Files:N0} files  ·  {EntryPresentation.FormatFileSize(p.Bytes)}  ·  {p.Item}");
        }, ct);
        if (_closed) return;
        if (result.CanRetry) _retry = request;
        var message = (result.Cancelled ? "Cancelled" : direction) +
            $"  ·  {result.Completed:N0} files  ·  {result.Skipped:N0} skipped  ·  {result.Failed:N0} failed";
        if (result.Problem is { Length: > 0 }) message += "  ·  " + result.Problem;
        try
        {
            if (request.Upload) await ReloadAsync(ct);
            else await _owner.RefreshProviderDownloadAsync(request.Destination);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { message += $"  ·  Refresh failed. {ex.Message}"; }
        Say(message);

        static bool IsDisk(string path) => Path.IsPathFullyQualified(path) && !ArchivePaths.IsInsideArchivePath(path)
            && !path.StartsWith(@"\\.\", StringComparison.Ordinal) && !path.StartsWith(@"\\?\", StringComparison.Ordinal);
    });

    private void OnDragLocal(object sender, DragEventArgs e)
    {
        if (Working || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.AcceptedOperation = DataPackageOperation.Copy;
        e.DragUIOverride.Caption = $"Upload to {Session.Name} · {_directory.Path}";
        e.Handled = true;
    }

    private async void OnDropLocal(object sender, DragEventArgs e)
    {
        if (Working || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.Handled = true;
        var destination = _directory.Path;
        try
        {
            var deferral = e.GetDeferral();
            string[] paths;
            try { paths = await _owner.ProviderUploadPathsAsync(e); }
            finally { deferral.Complete(); }
            if (!_closed) await ConfirmTransferAsync(new(true, paths, destination, PluginFileConflict.Error));
        }
        catch (Exception ex) { if (!_closed) Say(ex.Message); }
    }

    private void OnStarting(object sender, DragItemsStartingEventArgs args)
    {
        var paths = args.Items.OfType<ProviderFileRow>().Select(row => row.Entry.Path).ToArray();
        if (paths.Length == 0 || Working) { args.Cancel = true; return; }
        _owner.StartProviderDrag(this, paths, args.Data);
    }

    private void OnCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) => _owner.EndProviderDrag(this);
}
