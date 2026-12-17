using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.Core;
using SimpleFile.PluginHost;
using SimpleFile.PluginSdk;
using Windows.ApplicationModel.DataTransfer;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private readonly List<ProviderPaneView> _providerTabs = [];
    private bool _providerLeft, _resizingProvider;
    private double _providerRatio = .5;
    private ProviderPaneView? ActiveProvider => ProviderHost.Child as ProviderPaneView;
    private const string ProviderDragFormat = "SumaFile.ConnectionDrag";
    private (ProviderPaneView Source, string[] Paths)? _providerDrag;

    internal string ProviderLocalFolder => _workspace?.Active.Path ?? "";
    internal string[] ProviderLocalSelection => SelectedPaths ?? [];
    internal Task RefreshProviderDownloadAsync(string destination) =>
        _workspace?.RefreshAffectedPanesAsync([destination]) ?? Task.CompletedTask;

    private void OpenProviderPane(string pluginId, IPluginFileSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var record = _pluginIntegration.Manager?.EnabledPlugins.FirstOrDefault(plugin => plugin.Id == pluginId);
        if (record == null || _workspace == null || !_pluginIntegration.HasActiveSession)
            throw new InvalidOperationException("This connection plugin is no longer active.");
        if (record.Discovered.Manifest?.Permissions.Contains("network") != true)
            throw new InvalidOperationException("A connection pane requires the network permission.");
        var pane = new ProviderPaneView(this, pluginId, record.Epoch, session);
        _providerTabs.Add(pane);
        SelectProviderPane(pane);
        _ = pane.StartAsync();
    }

    private void RetireProviderPanes(IReadOnlyList<PluginRecord> enabled)
    {
        foreach (var pane in _providerTabs.Where(tab => !enabled.Any(plugin =>
                     plugin.Id == tab.PluginId && plugin.Epoch == tab.Epoch)).ToArray())
            RemoveProviderPane(pane);
    }

    internal Task CloseProviderPaneAsync(ProviderPaneView pane) =>
        RunUiActionAsync("Disconnect", () => ConfirmAndCloseProviderPaneAsync(pane));

    private async Task ConfirmAndCloseProviderPaneAsync(ProviderPaneView pane)
    {
        if (pane.Working)
        {
            var ask = new ContentDialog
            {
                Title = "Disconnect while busy?", Content = $"Cancel the current operation on {pane.Session.Name} and close the connection?",
                PrimaryButtonText = "Cancel and disconnect", CloseButtonText = "Stay connected",
                DefaultButton = ContentDialogButton.Close, XamlRoot = Content.XamlRoot,
            };
            if (await DialogHost.ShowAsync(ask) != ContentDialogResult.Primary) return;
        }
        RemoveProviderPane(pane);
    }

    private void RemoveProviderPane(ProviderPaneView pane)
    {
        if (!_providerTabs.Remove(pane)) return;
        EndProviderDrag(pane);
        pane.Disconnect();
        SelectProviderPane(ActiveProvider == pane ? _providerTabs.LastOrDefault() : ActiveProvider);
    }

    private void SelectProviderPane(ProviderPaneView? active)
    {
        ProviderHost.Child = active;
        ConnectionTabs.Children.Clear();
        ProviderSurface.Visibility = ProviderGrip.Visibility = active == null ? Visibility.Collapsed : Visibility.Visible;
        LayoutProvider();
        if (_workspace != null && _pluginIntegration.HasActiveSession)
            RefreshPrimaryToolbarActionChrome(_workspace.Settings.CommandSurface.ToolbarDisplayMode == ToolbarActionCatalog.IconAndLabelDisplayMode);
        if (active == null) return;
        active.UpdateLocalTarget();
        foreach (var pane in _providerTabs)
        {
            var session = pane.Session;
            var label = $"{session.Protocol}  ·  {session.Name}" + (session.Insecure ? "  ·  Insecure" : "");
            var tab = new Button
            {
                Style = (Style)Application.Current.Resources["SfGhostButtonStyle"], Padding = new Thickness(10, 5, 7, 5),
                Content = new TextBlock { Text = label, FontSize = 13, MaxWidth = 208, TextTrimming = TextTrimming.CharacterEllipsis },
                Foreground = Brush(session.Insecure ? "SystemFillColorCriticalBrush" : "SfTextPrimaryBrush"),
            };
            AutomationProperties.SetName(tab, label);
            ToolTipService.SetToolTip(tab, label);
            tab.Click += (_, _) => SelectProviderPane(pane);
            var close = new Button
            {
                Content = new FontIcon { Glyph = "\uE711", FontSize = 11 },
                Style = (Style)Application.Current.Resources["SfGhostButtonStyle"],
                Padding = new Thickness(6), VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(close, "Disconnect " + session.Name);
            ToolTipService.SetToolTip(close, "Disconnect");
            close.Click += async (_, _) => await CloseProviderPaneAsync(pane);
            ConnectionTabs.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(6), Background = Brush(active == pane ? "SfAccentSoftBrush" : "SfBgSecondaryBrush"),
                Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { tab, close } },
            });
        }
    }

    private void LayoutProvider()
    {
        var open = ActiveProvider != null;
        Grid.SetColumn(PanesGrid, open && _providerLeft ? 2 : 0);
        Grid.SetColumn(ProviderSurface, open && _providerLeft ? 0 : 2);
        ProviderGripColumn.Width = new GridLength(open ? 8 : 0);
        var left = _providerLeft ? _providerRatio : 1 - _providerRatio;
        LocalFilesColumn.Width = new GridLength(open ? left : 1, GridUnitType.Star);
        ProviderColumn.Width = new GridLength(open ? 1 - left : 0, GridUnitType.Star);
    }

    private void OnSwapProviderSide(object sender, RoutedEventArgs args)
    {
        _providerLeft = !_providerLeft;
        LayoutProvider();
    }

    private void OnProviderGripReset(object sender, DoubleTappedRoutedEventArgs args)
    {
        _providerRatio = .5;
        LayoutProvider();
    }

    private void OnProviderGripPressed(object sender, PointerRoutedEventArgs args)
    {
        _resizingProvider = ProviderGrip.CapturePointer(args.Pointer);
        args.Handled = true;
    }

    private void OnProviderGripMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!_resizingProvider || FilePanes.ActualWidth <= 0) return;
        var min = Math.Min(.48, 290 / FilePanes.ActualWidth);
        var position = args.GetCurrentPoint(FilePanes).Position.X / FilePanes.ActualWidth;
        _providerRatio = Math.Clamp(_providerLeft ? position : 1 - position, min, 1 - min);
        LayoutProvider();
        args.Handled = true;
    }

    private void OnProviderGripReleased(object sender, PointerRoutedEventArgs args)
    {
        if (!_resizingProvider) return;
        _resizingProvider = false;
        ProviderGrip.ReleasePointerCapture(args.Pointer);
        args.Handled = true;
    }

    private bool ProviderFocused()
    {
        if (ActiveProvider is null || Content.XamlRoot == null) return false;
        for (var item = FocusManager.GetFocusedElement(Content.XamlRoot) as DependencyObject; item != null; item = VisualTreeHelper.GetParent(item))
            if (item == ProviderSurface) return true;
        return false;
    }

    internal async Task<string[]> ProviderUploadPathsAsync(DragEventArgs e)
    {
        if (_dragPaths.Length != 0) return _dragPaths;
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return [];
        return await ReadPackageAsync(e.DataView, ReadStoragePathsAsync);
    }

    internal void StartProviderDrag(ProviderPaneView source, string[] paths, DataPackage data)
    {
        _providerDrag = (source, paths);
        data.SetData(ProviderDragFormat, "files");
        data.RequestedOperation = DataPackageOperation.Copy;
    }

    internal void EndProviderDrag(ProviderPaneView source)
    {
        if (_providerDrag?.Source == source) _providerDrag = null;
        ClearPaneDragHighlights();
    }

    internal async Task<PluginFileResult> RunProviderTransferAsync(ProviderPaneView pane, PluginFileTransfer request,
        Action<PluginFileProgress> onProgress, CancellationToken token)
    {
        if (_transfer is not { } manager) throw new InvalidOperationException("Transfers are not available.");
        var session = pane.Session;
        var title = (request.Upload ? "Upload to " : "Download from ") + session.Name;
        PluginFileResult? result = null;
        var operation = manager.EnqueueExternal(title, request.Destination, async (row, cancel) =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, token);
            if (request.Upload && request.Sources.Count != 0)
                manager.TrackExternalTransfer(row, [.. request.Sources], request.Sources[0]);
            else if (!request.Upload)
                manager.TrackExternalTransfer(row, [], request.Destination);
            var progress = new Progress<PluginFileProgress>(p =>
            {
                if (row.IsTerminal || token.IsCancellationRequested) return;
                row.ApplyExternalProgress((long)Math.Min(p.Bytes, long.MaxValue), (long)Math.Min(p.Total, long.MaxValue),
                    $"{p.Files:N0} files  ·  {p.Item}", p.Transferred);
                onProgress(p);
            });
            result = await session.TransferAsync(request, progress, linked.Token);
            if (result.Cancelled) return TransferOperationStatus.Cancelled;
            if (result.Failed == 0) return TransferOperationStatus.Completed;
            row.SetErrorMessage(result.Problem ?? $"{result.Failed:N0} failed items.");
            return TransferOperationStatus.Failed;
        });
        ScheduleTransferWindowReveal(operation);
        var status = await operation.CompletionTask;
        if (result != null) return result;
        if (status == TransferOperationStatus.Cancelled) throw new OperationCanceledException(token);
        throw new IOException(string.IsNullOrWhiteSpace(operation.ErrorMessage) ? "The transfer stopped." : operation.ErrorMessage);
    }
}
