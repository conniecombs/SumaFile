using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SimpleFile.PluginHost.Contributions;
using SimpleFile.PluginSdk;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace SimpleFile.App;

public sealed partial class ProviderPaneView : UserControl
{
    private readonly MainWindow _owner;
    private readonly ProviderDirectory _directory;
    private CancellationTokenSource? _work, _render;
    private bool _closed;
    private ProviderSort _sort;
    private bool _desc;
    private PluginFileTransfer? _retry;

    internal string PluginId { get; }
    internal int Epoch { get; }
    internal IPluginFileSession Session { get; }
    internal bool Working => _work is not null;
    internal string CurrentPath => _directory.Path;
    internal ListView FileList => Files;

    internal ProviderPaneView(MainWindow owner, string id, int epoch, IPluginFileSession session)
    {
        _owner = owner;
        PluginId = id;
        Epoch = epoch;
        Session = session;
        _directory = new(session);
        InitializeComponent();
        SizeChanged += (_, args) =>
        {
            ByDate.Visibility = args.NewSize.Width < 440 ? Visibility.Collapsed : Visibility.Visible;
            UploadLabel.Visibility = DownloadLabel.Visibility = args.NewSize.Width < 400 ? Visibility.Collapsed : Visibility.Visible;
        };
        ToolTipService.SetToolTip(Upload, "Upload the selection from the local pane");
        ToolTipService.SetToolTip(Download, "Download the server selection to the local pane");
    }

    internal Task StartAsync() => GoAsync(Session.StartPath);

    internal void UpdateLocalTarget()
    {
        if (_closed) return;
        Target.Text = $"Local folder   {_owner.ProviderLocalFolder}";
        ToolTipService.SetToolTip(Target, Target.Text);
    }

    internal void Disconnect()
    {
        if (_closed) return;
        _closed = true;
        _render?.Cancel();
        if (_work is null) _ = ReleaseAsync();
        else _work.Cancel();
    }

    private async Task ReleaseAsync()
    {
        try { await Session.DisposeAsync(); }
        catch (Exception ex) { App.LogCrash("Closing a connection pane", ex); }
    }

    private void Say(string text)
    {
        Status.Text = text;
        ToolTipService.SetToolTip(Status, text);
    }

    private async Task WorkAsync(Func<CancellationToken, Task> operation)
    {
        if (_closed || Working) return;
        using var work = new CancellationTokenSource();
        _work = work;
        _render?.Cancel();
        Buttons();
        try { await operation(work.Token); }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { if (!_closed) Say("Cancelled."); }
        catch (Exception ex) { if (!_closed) { Address.Text = _directory.Path; Say(ex.Message); } }
        finally
        {
            _work = null;
            if (_closed) await ReleaseAsync();
            else Buttons();
        }
    }

    private void Buttons()
    {
        var count = Files.SelectedItems.Count;
        var ready = !Working;
        Back.IsEnabled = ready && _directory.Back != null;
        Forward.IsEnabled = ready && _directory.Forward != null;
        Up.IsEnabled = ready && _directory.Parent != null;
        Upload.IsEnabled = Filter.IsEnabled = Address.IsEnabled = Refresh.IsEnabled = NewFolder.IsEnabled =
            Files.IsEnabled = More.IsEnabled = Heading.IsHitTestVisible = ready;
        Rename.IsEnabled = count == 1 && ready;
        CopyPath.IsEnabled = Delete.IsEnabled = Download.IsEnabled = count > 0 && ready;
        Stop.Visibility = Busy.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        Retry.Visibility = ready && _retry != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateLocalTarget();
    }

    private void OnRowSize(object sender, SizeChangedEventArgs e)
    {
        if (sender is Grid row && row.Children.Count == 4)
            row.Children[2].Visibility = e.NewSize.Width < 412 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DescribeSelection()
    {
        var selected = Files.SelectedItems.Count;
        var count = Files.Items.Count == _directory.Total ? $"{_directory.Total:N0} items" : $"{Files.Items.Count:N0} of {_directory.Total:N0} items";
        Say(selected == 0 ? count : $"{selected:N0} selected  ·  {count}");
    }

    private void OnSelection(object sender, SelectionChangedEventArgs e)
    {
        if (_closed || Working) return;
        Buttons();
        DescribeSelection();
    }

    private Task GoAsync(string? path, ProviderVisit visit = ProviderVisit.Open) =>
        path is null ? Task.CompletedTask : WorkAsync(async ct =>
        {
            Say("Opening " + path);
            await _directory.NavigateAsync(path, visit, ct);
            ct.ThrowIfCancellationRequested();
            if (visit != ProviderVisit.Refresh) Filter.Text = "";
            Address.Text = _directory.Path;
            await RenderAsync();
        });

    private async Task RenderAsync(bool debounce = false)
    {
        if (_closed) return;
        _render?.Cancel();
        using var render = CancellationTokenSource.CreateLinkedTokenSource(_work?.Token ?? default);
        _render = render;
        try
        {
            if (debounce) await Task.Delay(100, render.Token);
            var filter = Filter.Text;
            var hidden = Hidden.IsChecked;
            var (sort, desc) = (_sort, _desc);
            var rows = await Task.Run(() => _directory.Visible(sort, desc, filter, hidden, render.Token), render.Token);
            if (render.IsCancellationRequested || _closed) return;
            Files.ItemsSource = rows;
            if (rows.Count > 0) Files.ScrollIntoView(rows[0]);
            Empty.Text = rows.Count > 0 ? "" : _directory.Total == 0 ? "This folder is empty." : "No matching items.";
            ByName.Content = Title("Name", ProviderSort.Name);
            ByDate.Content = Title("Modified", ProviderSort.Modified);
            BySize.Content = Title("Size", ProviderSort.Size);
            DescribeSelection();
            Buttons();
        }
        catch (OperationCanceledException) when (render.IsCancellationRequested) { }
        catch (Exception ex) { if (!_closed) Say(ex.Message); }
        finally { if (_render == render) _render = null; }

        string Title(string name, ProviderSort field) => _sort != field ? name : name + (_desc ? "  ↓" : "  ↑");
    }

    private void OnFilter(object sender, TextChangedEventArgs args)
    {
        if (!Working && Files != null) _ = RenderAsync(true);
    }

    private void OnSort(object sender, RoutedEventArgs e)
    {
        if (Working || sender is not Button { Tag: string tag } || !Enum.TryParse<ProviderSort>(tag, out var sort)) return;
        _desc = _sort == sort ? !_desc : sort != ProviderSort.Name;
        _sort = sort;
        _ = RenderAsync();
    }

    private void OnHidden(object sender, RoutedEventArgs args) => _ = RenderAsync();
    private void OnBack(object sender, RoutedEventArgs args) => _ = GoAsync(_directory.Back, ProviderVisit.Back);
    private void OnForward(object sender, RoutedEventArgs args) => _ = GoAsync(_directory.Forward, ProviderVisit.Forward);
    private void OnUp(object sender, RoutedEventArgs args) => _ = GoAsync(_directory.Parent);
    private void OnStart(object sender, RoutedEventArgs args) => _ = StartAsync();
    private void OnRefresh(object sender, RoutedEventArgs args) => _ = GoAsync(_directory.Path, ProviderVisit.Refresh);
    private void OnCancel(object sender, RoutedEventArgs args) => _work?.Cancel();
    private void OnDisconnect(object sender, RoutedEventArgs args) => _ = _owner.CloseProviderPaneAsync(this);

    private void OnAddress(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            _ = GoAsync(Address.Text);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Address.Text = _directory.Path;
            Files.Focus(FocusState.Keyboard);
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter || Working) return;
        e.Handled = true;
        OpenSelected();
    }

    private ProviderFileRow? UnderPointer(object source)
    {
        for (var element = source as DependencyObject; element != null && element != Files; element = VisualTreeHelper.GetParent(element))
            if (element is ListViewItem { Content: ProviderFileRow row }) return row;
        return null;
    }

    private void OnDoubleTap(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (UnderPointer(e.OriginalSource) is not { } row) return;
        Files.SelectedItem = row;
        OpenSelected();
        e.Handled = true;
    }

    private void OpenSelected()
    {
        if (Files.SelectedItems.Count == 1 && Files.SelectedItem is ProviderFileRow { Entry.Directory: true } folder)
            _ = GoAsync(folder.Entry.Path);
        else if (Files.SelectedItems.Count > 0) _ = DownloadAsync(_owner.ProviderLocalFolder, SelectedPaths());
    }

    private void OnRightTap(object sender, RightTappedRoutedEventArgs e)
    {
        if (Working) return;
        var row = UnderPointer(e.OriginalSource);
        if (row != null && !Files.SelectedItems.Contains(row)) Files.SelectedItem = row;
        var menu = new MenuFlyout();
        void Add(string text, RoutedEventHandler handler)
        {
            var action = new MenuFlyoutItem { Text = text };
            action.Click += handler;
            menu.Items.Add(action);
        }
        if (row != null)
        {
            if (Files.SelectedItems.Count == 1 && row.Entry.Directory) Add("Open", (_, _) => OpenSelected());
            Add("Download to local pane…", OnDownload);
            Add("Copy server paths", OnCopyPath);
            if (Files.SelectedItems.Count == 1) Add("Rename…", OnRename);
            Add("Delete…", OnDelete);
        }
        else
        {
            Add("Upload local selection…", OnUpload);
            Add("New folder…", OnNew);
            Add("Refresh", OnRefresh);
        }
        menu.ShowAt(Files, new FlyoutShowOptions { Position = e.GetPosition(Files) });
        e.Handled = true;
    }

    internal bool Shortcut(string id)
    {
        switch (id)
        {
            case "nav.back": _ = GoAsync(_directory.Back, ProviderVisit.Back); break;
            case "nav.forward": _ = GoAsync(_directory.Forward, ProviderVisit.Forward); break;
            case "nav.parent": _ = GoAsync(_directory.Parent); break;
            case "nav.home": _ = StartAsync(); break;
            case "directory.refresh": _ = GoAsync(_directory.Path, ProviderVisit.Refresh); break;
            case "path.focus": Address.Focus(FocusState.Keyboard); Address.SelectAll(); break;
            case "file.open": OpenSelected(); break;
            case "file.rename": _ = EditAsync(true); break;
            case "file.newFolder": _ = EditAsync(false); break;
            case "file.delete.permanent":
            case "file.delete.trash": _ = DeleteAsync(); break;
            case "file.copy":
            case "file.copyPath": CopyPaths(); break;
            case "selection.all": Files.SelectAll(); break;
            case "tabs.close": _ = _owner.CloseProviderPaneAsync(this); break;
            case "pane.copyToOther": _ = DownloadAsync(_owner.ProviderLocalFolder, SelectedPaths()); break;
            default: return false;
        }
        return true;
    }
}
