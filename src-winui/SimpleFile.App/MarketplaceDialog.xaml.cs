using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.PluginHost;
using SimpleFile.PluginHost.Discovery;
using SimpleFile.PluginHost.Install;

namespace SimpleFile.App;

public sealed partial class MarketplaceDialog : ContentDialog
{
    private readonly PluginManager _manager;
    private readonly Func<Task<string?>> _choose;
    private readonly CancellationToken _token;
    private readonly string _installRoot;
    private string _directory = PluginMarketplace.DefaultDirectory;
    private IReadOnlyList<MarketplaceItem> _items = [];
    private CancellationTokenSource? _work;
    private bool _closed;
    private MarketplaceItem? _confirm;
    private PluginRecord? _review;

    private MarketplaceDialog(XamlRoot root, PluginManager manager, Func<Task<string?>> choose, string installRoot, CancellationToken token)
    {
        _manager = manager;
        _choose = choose;
        _token = token;
        _installRoot = installRoot;
        InitializeComponent();
        XamlRoot = root;
        Body.Width = Math.Clamp(root.Size.Width - 132, 340, 940);
        Body.Height = Math.Clamp(root.Size.Height - 225, 325, 630);
        if (Body.Width < 700)
        {
            Right.Width = new GridLength(0);
            Lower.Height = new GridLength(1.5, GridUnitType.Star);
            Grid.SetRow(DetailBox, 1);
            Grid.SetColumn(DetailBox, 0);
            Panels.ColumnSpacing = 0;
            Grid.SetColumn(Buttons, 0);
            Grid.SetRow(Buttons, 1);
        }
        Filter.SelectedIndex = 0;
        Opened += async (_, _) => await ScanAsync();
        Closed += (_, _) => { _closed = true; _work?.Cancel(); };
    }

    internal static async Task ShowMarketplaceAsync(XamlRoot root, PluginManager manager,
        Func<Task<string?>> choose, CancellationToken token)
    {
        if (MainWindow.StartedWithoutPlugins)
            throw new InvalidOperationException("Start SumaFile with plugins enabled to browse the marketplace.");
        var browser = new MarketplaceDialog(root, manager, choose, PluginDiscovery.PackageRoot(), token);
        if (await DialogHost.ShowAsync(browser, token) != ContentDialogResult.Primary || browser._review is not { } record) return;
        var consent = new PluginConsentDialog(record) { XamlRoot = root };
        if (await DialogHost.ShowAsync(consent, token) != ContentDialogResult.Primary) return;
        await manager.EnableReviewedAsync(record, token);
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (_work is not null || _closed) return;
        using var source = CancellationTokenSource.CreateLinkedTokenSource(_token);
        _work = source;
        IsPrimaryButtonEnabled = Body.IsHitTestVisible = false;
        Query.IsEnabled = Filter.IsEnabled = Catalog.IsEnabled = false;
        Busy.Visibility = Visibility.Visible;
        CloseButtonText = "Stop";
        try { await work(source.Token); }
        catch (OperationCanceledException) { Say("Stopped. Refresh to see the current packages."); }
        catch (Exception e) { Say(e.Message); }
        finally
        {
            _work = null;
            if (!_closed)
            {
                CloseButtonText = "Close";
                Body.IsHitTestVisible = Query.IsEnabled = Filter.IsEnabled = Catalog.IsEnabled = true;
                Busy.Visibility = Visibility.Collapsed;
                ShowSelected();
            }
        }
    }

    private void Say(string text)
    {
        if (_closed) return;
        Status.Text = text;
        ToolTipService.SetToolTip(Status, text);
    }

    private Task ScanAsync() => RunAsync(async token =>
    {
        Say("Reading local package details…");
        await PopulateAsync(null, token);
    });

    private async Task PopulateAsync(string? select, CancellationToken token)
    {
        var directory = _directory;
        var source = directory == PluginMarketplace.DefaultDirectory ? "Offline collection" : "Selected folder";
        SourceLabel.Text = $"{source}  ·  {directory}";
        ToolTipService.SetToolTip(SourceLabel, directory);
        Reset.IsEnabled = directory != PluginMarketplace.DefaultDirectory;
        _items = [];
        Catalog.ItemsSource = null;
        var scan = await Task.Run(() => PluginMarketplace.Scan(directory, token), token);
        token.ThrowIfCancellationRequested();
        _items = MarketplaceItem.Combine(scan, _manager.Plugins);
        if (select != null) Filter.SelectedIndex = 0;
        ListResults(select);
    }

    private void ListResults(string? select = null)
    {
        if (Catalog == null || Query == null || Filter == null) return;
        var selected = select ?? (Catalog.SelectedItem as MarketplaceItem)?.Manifest?.Id;
        var found = _items.Where(i => i.Matches(Query.Text, Filter.SelectedIndex)).ToArray();
        Catalog.ItemsSource = found;
        Catalog.SelectedItem = found.FirstOrDefault(i => i.Manifest?.Id == selected) ?? found.FirstOrDefault();
        if (Catalog.SelectedItem != null) Catalog.ScrollIntoView(Catalog.SelectedItem);
        Empty.Visibility = found.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowSelected();
        Say($"{found.Length:N0} shown  ·  {_items.Count(i => i.CanInstall):N0} available  ·  " +
            $"{_items.Count(i => i.Unavailable):N0} unavailable. Manage installed plugins in Settings.");
    }

    private void ShowSelected()
    {
        IsPrimaryButtonEnabled = false;
        _confirm = null;
        PrimaryButtonText = "Install";
        if (Catalog.SelectedItem is not MarketplaceItem item)
        {
            DetailBox.Visibility = Visibility.Collapsed;
            return;
        }
        DetailBox.Visibility = Visibility.Visible;
        Scroll.ChangeView(null, 0, null);
        Heading.Text = item.Name;
        DescriptionLine.Text = item.Details;
        VersionLine.Text = item.Manifest is { } manifest
            ? $"{item.Byline}  ·  SDK {manifest.SdkVersion}\n{manifest.Id}" : item.Badge;
        Advisory.Text = item.Badge;
        Declaration.Visibility = item.Manifest is null ? Visibility.Collapsed : Visibility.Visible;
        Origin.Text = item.Package is { } package
            ? $"{package.Path}\n{EntryPresentation.FormatFileSize((ulong)package.Bytes)}  ·  SHA-256\n{package.Sha256}" : item.Location;
        if (item.Manifest is not { } details) return;
        var commands = details.Contributions.Commands;
        Commands.Text = commands.Count > 0
            ? string.Join(Environment.NewLine, commands.Take(16).Select(cmd => cmd.Label)) +
                (commands.Count > 16 ? $"\nPlus {commands.Count - 16:N0} more" : "") : "No commands declared";
        Access.Text = (details.Permissions.Count > 0 ? string.Join("  ·  ", details.Permissions) : "No permissions declared") +
            (details.Backend is { } backend ? $"\nRuns {backend.Executable}" : "\nNo background process");
        Trust.Text = item.Installed is { } current && item.Package == null
            ? PluginConsentDialog.SignatureText(current.Signature)
            : "The package supplies these details. Plugins run with your permissions. Review the signature and the publisher before enabling.";
        if (item.CanInstall)
        {
            if (item.Installed is { } old)
            {
                Advisory.Text = $"Installed version {old.Discovered.Manifest?.Version}. Approval is required again after updating.";
                if (old.State is PluginState.Enabled or PluginState.Faulted or PluginState.LoadFailed)
                {
                    Advisory.Text += " Disable it in Settings before updating.";
                    PrimaryButtonText = "Update";
                    return;
                }
                PrimaryButtonText = "Update";
            }
            IsPrimaryButtonEnabled = _work == null;
        }
        else if (item.Installed is { State: PluginState.NeedsConsent or PluginState.Disabled })
        {
            PrimaryButtonText = "Review and enable…";
            IsPrimaryButtonEnabled = _work == null;
        }
        else PrimaryButtonText = item.Unavailable ? "Unavailable" : "Installed";
    }

    private void OnQuery(object sender, TextChangedEventArgs args) => ListResults();
    private void OnFilter(object sender, SelectionChangedEventArgs args) => ListResults();
    private void OnSelection(object sender, SelectionChangedEventArgs args) => ShowSelected();
    private async void OnDefault(object sender, RoutedEventArgs e)
    {
        _directory = PluginMarketplace.DefaultDirectory;
        await ScanAsync();
    }

    private async void OnReload(object sender, RoutedEventArgs e) => await RunAsync(async token =>
    {
        await _manager.RescanAsync(token);
        await PopulateAsync(null, token);
    });

    private async void OnChoose(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_work != null || await _choose() is not { } path || _closed) return;
            _directory = path;
            await ScanAsync();
        }
        catch (Exception ex) { Say(ex.Message); }
    }

    private void OnPrimary(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (_work != null || Catalog.SelectedItem is not MarketplaceItem item || !IsPrimaryButtonEnabled) return;
        if (!item.CanInstall || item.Package is not { } package)
        {
            if (item.Installed is { State: PluginState.NeedsConsent or PluginState.Disabled } record)
            {
                _review = record;
                args.Cancel = false;
            }
            return;
        }
        if (item.Installed != null && !ReferenceEquals(item, _confirm))
        {
            _confirm = item;
            PrimaryButtonText = "Confirm update";
            Say($"Replace {item.Installed.Id} with {package.Manifest.Version}? The plugin will stay disabled until you approve it again.");
            return;
        }
        _ = RunAsync(async token =>
        {
            Say($"Checking and installing {item.Name}…");
            await _manager.InstallReviewedPackageAsync(package, _installRoot, item.ReplaceHash, token);
            await PopulateAsync(package.Manifest.Id, token);
            Say($"Installed {item.Name}. Review it before enabling.");
        });
    }

    private void OnClose(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_work == null) return;
        args.Cancel = true;
        _work.Cancel();
    }
}
