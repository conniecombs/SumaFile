using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private bool HomeOpen => HomeSurface.Visibility == Visibility.Visible;
    private HomePreferences _homePreferences = new();
    private bool _checkedHome;

    private async Task MaybeShowHomeAsync(ExplorerWorkspace workspace)
    {
        if (_checkedHome || workspace.FileOps is not { } settings) return;
        _checkedHome = true;
        try
        {
            var prefs = await HomePreferences.ReadAsync(settings).ConfigureAwait(false);
            if (prefs.ShowAtStartup)
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (workspace == _workspace && !HomeOpen && !DialogHost.IsDialogOpen)
                        _ = RunUiActionAsync("Home", ShowHomeAsync);
                });
        }
        catch (Exception e) { App.LogCrash("Loading Home preferences", e); }
    }

    private void CloseHome()
    {
        HomeSurface.Visibility = Visibility.Collapsed;
        HomeSurface.Content = null;
        ExplorerShell.Visibility = Visibility.Visible;
        if (_workspace is not null) SyncFromWorkspace();
    }

    private void ChooseHomeAction(HomeAction action)
    {
        CloseHome();
        _ = RunUiActionAsync(action.Name, action.Execute);
    }

    private async Task ShowHomeAsync()
    {
        if (HomeOpen) { CloseHome(); return; }
        if (_workspace is not { FileOps: { } backend } workspace) return;
        _homePreferences = await HomePreferences.ReadAsync(backend);
        if (_workspace != workspace || HomeOpen) return;
        var view = new HomeView(workspace.Active.Path, CloseHome, () => _ = RunUiActionAsync("Home", CustomizeHomeAsync),
            () => _ = RunUiActionAsync("SumaFile Help", () => ShowHelpAsync(shortcuts: false)),
            query => ChooseHomeAction(new("Search everywhere", "", "", () => FindEverywhereAsync(query))), ChooseHomeAction);
        HomeSurface.Content = view;
        ExplorerShell.Visibility = Visibility.Collapsed;
        HomeSurface.Visibility = Visibility.Visible;
        await LoadHomeAsync(view, workspace);
    }

    private async Task LoadHomeAsync(HomeView view, ExplorerWorkspace workspace)
    {
        if (workspace.FileOps is not { } backend) return;
        var config = _homePreferences;
        var count = config.Rows;
        var active = config.Order.Except(config.Hidden).ToArray();
        var errors = new List<string>();
        async Task<IReadOnlyList<T>> Read<T>(HomeSection section, Func<Task<IReadOnlyList<T>>> load)
        {
            if (!active.Contains(section)) return [];
            try { return await load(); }
            catch (Exception e) { errors.Add($"{HomePreferences.Label(section)} · {e.Message}"); return []; }
        }
        var session = workspace.OperationLog.ToArray();
        var profiles = Read(HomeSection.Workspaces, () => workspace.ListWorkspaceProfilesAsync());
        var pairs = Read(HomeSection.Pairs, () => SyncPair.ReadAsync(backend));
        var queue = Read(HomeSection.Transfers, () => Task.Run(_savedTransfers.Available));
        var history = Read(HomeSection.Activity, () => Task.Run(() => OperationHistory.Load(backend.Journal, session)));
        await Task.WhenAll(profiles, pairs, queue, history);
        if (_workspace != workspace || !ReferenceEquals(view, HomeSurface.Content)) return;

        HomeAction Folder(string path, string? name = null)
        {
            var (title, caption) = HomePreferences.Folder(path, name);
            return new(title, path, "\uE8B7", () => workspace.NavigatePaneAsync(workspace.ActivePane, path), "SfFolderBrush", caption);
        }
        HomeAction Command(string name, string command, string glyph = "", string detail = "") =>
            new(name, detail, glyph, () => RunAppCommandAsync(command));
        var recent = workspace.RecentPaths.Distinct(PathRules.PathComparer).Take(count).Select(p => Folder(p));
        var bookmarks = workspace.Bookmarks.Take(count).Select(b => Folder(b.Path, b.Name));
        var saved = config.Workspaces(await profiles).Select(p =>
            new HomeAction(p.Name, HomePreferences.WorkspaceDetail(p),
                "\uE8A9", () => ProfilePresenter.ApplyWorkspaceProfileByIdAsync(p.Id)));
        var sync = (await pairs).OrderByDescending(p => p.LastRun).Take(count).Select(p => new HomeAction(p.Name,
            $"{p.Left}  {(p.Mode == SyncMode.TwoWay ? "↔" : p.Mode == SyncMode.MirrorToRight ? "→" : "←")}  {p.Right}",
            "\uE895", () => ShowSyncAsync(p, preview: true)));
        var transfers = (_transfer?.Operations.Where(o => !o.IsTerminal)
            .Select(o => Command($"{o.Title} · {o.StatusLabel}", "transfers", "\uE896", o.RouteText)) ?? [])
            .Concat((await queue).Select(j => new HomeAction(j.Label, j.Route, j.Icon, () => ShowSavedTransfersAsync(j.Id))));
        var logs = (await history).Take(count).Select(row => Command(row.Title, "operation-history", "\uE81C",
            row.Record.Destination.Length > 0 ? row.Record.Destination : row.Record.Sources.FirstOrDefault() ?? row.Summary));
        HomeGroup Group(HomeSection s) => s switch
        {
            HomeSection.Recent => new(s, recent.ToArray(), "The folders you visit will appear here.", Folder(workspace.HomePath, "User folder")),
            HomeSection.Bookmarks => new(s, bookmarks.ToArray(), "Bookmark a folder to keep it here.", new("Bookmark current", "", "", BookmarkCurrentFolderAsync)),
            HomeSection.Workspaces => new(s, saved.ToArray(), "Save your tabs and pane layout as a workspace.", new("Save current", "", "", ProfilePresenter.PromptSaveWorkspaceProfileAsync)),
            HomeSection.Pairs => new(s, sync.ToArray(), "Choose two folders, preview the changes and save the pair.", new("New pair", "", "", SyncFoldersAsync)),
            HomeSection.Transfers => new(s, transfers.Take(count).ToArray(), "No active or unfinished transfers.", Command("View transfers", "transfers")),
            _ => new(s, logs.ToArray(), "Finished operations will appear here.", Command("Search history", "operation-history")),
        };
        view.ShowContent([
            Command("New window", "new-window", "\uE8A7"),
            Command("Sync folders", "sync-folders", "\uE895"),
            Command("Disk space map", "space-map", "\uE9D2"),
            Command("Unfinished transfers", "unfinished-transfers", "\uE823"),
            Command("Find files", "find-files", "\uE721"),
            Command("Ratings and labels", "find-annotations", "\uE734"),
            Command("Split or join files", "file-parts", "\uE8A5"),
            Command("Workflows", "workflows", "\uE7C1"),
        ], active.Select(Group), string.Join("\n", errors));
    }

    private async Task CustomizeHomeAsync()
    {
        if (HomeSurface.Content is not HomeView view || _workspace is not { FileOps: { } settings } workspace) return;
        var order = _homePreferences.Order.ToList();
        var hidden = _homePreferences.Hidden.ToHashSet();
        var rows = new NumberBox { Header = "Items in each section", Minimum = 1, Maximum = 12, Value = _homePreferences.Rows,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
        var startup = new CheckBox { Content = "Show Home when SumaFile starts", IsChecked = _homePreferences.ShowAtStartup };
        var sections = new StackPanel { Spacing = 4 };
        void Arrange()
        {
            sections.Children.Clear();
            foreach (var section in order)
            {
                var label = HomePreferences.Label(section);
                var show = new CheckBox { Content = label, IsChecked = !hidden.Contains(section) };
                show.Checked += (_, _) => hidden.Remove(section);
                show.Unchecked += (_, _) => hidden.Add(section);
                Button Reorder(int step)
                {
                    var index = order.IndexOf(section);
                    var button = new Button { Content = step == -1 ? "↑" : "↓", IsEnabled = index + step >= 0 && index + step < order.Count };
                    AutomationProperties.SetName(button, $"Move {label} {(step == -1 ? "up" : "down")}");
                    button.Click += (_, _) =>
                    {
                        order.RemoveAt(index);
                        order.Insert(index + step, section);
                        Arrange();
                    };
                    return button;
                }
                var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6,
                    HorizontalAlignment = HorizontalAlignment.Right, Children = { Reorder(-1), Reorder(1) } };
                sections.Children.Add(new Grid { Children = { show, buttons } });
            }
        }
        Arrange();
        var dialog = new ContentDialog
        {
            Title = "Customize Home", XamlRoot = Content.XamlRoot, PrimaryButtonText = "Save",
            SecondaryButtonText = "Reset", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { MinWidth = 350, Spacing = 12, Children = { sections, rows, startup } },
        };
        var result = await DialogHost.ShowAsync(dialog);
        if (result == ContentDialogResult.None) return;
        var next = result == ContentDialogResult.Secondary ? new HomePreferences() : new HomePreferences
        {
            Hidden = hidden.ToArray(), Order = order.ToArray(), Rows = double.IsFinite(rows.Value) ? (int)rows.Value : 4,
            ShowAtStartup = startup.IsChecked == true,
        }.Normalize();
        await next.SaveAsync(settings);
        _homePreferences = next;
        await LoadHomeAsync(view, workspace);
    }
}
