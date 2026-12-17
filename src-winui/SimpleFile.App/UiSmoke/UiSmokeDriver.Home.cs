#if DEBUG
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeHomeAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var service = workspace.FileOps!;
        var settings = await HomePreferences.ReadAsync(service);
        var width = _window.AppWindow.Size;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Studio", "Product photos")).FullName;
        var archive = Directory.CreateDirectory(Path.Combine(root, "Archive", "2026")).FullName;
        var pair = new SyncPair { Name = "Photo library", Left = folder, Right = archive };
        WorkspaceProfile? saved = null;
        var user = workspace.CaptureLayout();
        try
        {
            await workspace.NavigatePaneAsync(PaneId.Primary, folder);
            workspace.AddBookmark(folder);
            saved = await workspace.SaveWorkspaceProfileAsync("Studio review");
            await SyncPair.SaveAsync(service, pair);
            await new HomePreferences().SaveAsync(service);
            await _tools.ShowHomeAsync();
            await Task.Delay(240);
            var view = (HomeView)_tools.HomeSurface.Content;
            SmokeAssert(_tools.HomeOpen && SmokeDescendants<Button>(view).Any(b => AutomationProperties.GetName(b).Contains(pair.Name)),
                "The saved pair was missing on Home.");
            SmokeAssert(SmokeDescendants<Button>(view).Any(b => AutomationProperties.GetName(b).Contains(saved.Name)),
                "Built-in templates displaced the user's saved workspace.");
            SmokeAssert(SmokeDescendants<TextBlock>(view).Any(t => t.Text.Contains("↔") && t.Text.EndsWith("2026")
                && t.Text.Contains("Product photos")), "A long sync path hid one end of the pair.");
            void CheckPanelEdges(HomeView home)
            {
                foreach (string element in new[] { "Heading", "Shortcuts", "Sections" })
                {
                    var panel = (Grid)home.FindName(element);
                    var x = panel.TransformToVisual(home).TransformPoint(new(0, 0)).X;
                    SmokeAssert(x >= 0 && x + panel.ActualWidth <= home.ActualWidth,
                        $"{element} runs from {x:F1} to {x + panel.ActualWidth:F1} in a {home.ActualWidth:F1} Home view.");
                }
            }
            var shortcuts = (Grid)view.FindName("Shortcuts");
            foreach (var caption in new[] { "Find files", "Ratings and labels", "Split or join files", "Workflows" })
                SmokeAssert(shortcuts.Children.OfType<Button>().Any(b => AutomationProperties.GetName(b) == caption && b.IsEnabled),
                    $"Missing Home shortcut for {caption}.");
            CheckPanelEdges(view);
            await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "home.png"));
            var customize = _tools.CustomizeHomeAsync();
            var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Customize Home");
            SmokeInvoke(SmokeDescendants<Button>(dialog).First(b => AutomationProperties.GetName(b) == "Move Workspaces up"));
            SmokeDescendants<CheckBox>(dialog).First(b => b.Content as string == "Recent activity").IsChecked = false;
            SmokeInvoke(SmokeDescendants<Button>(dialog).First(b => b.Name == "PrimaryButton"));
            await customize;
            _tools.CloseHome();
            await _tools.ShowHomeAsync();
            SmokeAssert(_tools.HomePreferences.Order[0] == HomeSection.Workspaces &&
                _tools.HomePreferences.Hidden.Contains(HomeSection.Activity), "Home did not retain its order and visibility.");
            SecondaryWindowChrome.Resize(_window, 760, 720);
            await Task.Delay(260);
            CheckPanelEdges((HomeView)_tools.HomeSurface.Content);
            await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "home-compact.png"));
            _tools.CloseHome();
            _window.AppWindow.Resize(width);
            var history = _tools.ShowOperationHistoryAsync();
            var historyDialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Operation history");
            var search = SmokeDescendants<TextBox>(historyDialog).First(t => t.PlaceholderText.Contains("Search files"));
            search.Text = "Photo archive";
            var list = SmokeDescendants<ListView>(historyDialog).First(l => AutomationProperties.GetName(l) == "Matching operations");
            await SmokeWaitAsync(() => list.Items.Count > 0 && list.Items.OfType<OperationHistoryRow>()
                .All(item => item.Record.Kind.Contains("Photo archive", StringComparison.OrdinalIgnoreCase)), "journal search");
            await Task.Delay(240);
            await SmokeCaptureAsync(historyDialog, Path.Combine(root, "history.png"));
            historyDialog.Hide();
            await history;
            results.Add(new { scenario = "home-and-history", passed = true });
            await SmokeCommandPaletteAsync(root, results);
        }
        finally
        {
            _commands.CloseCommandPalette();
            if (_tools.HomeOpen) _tools.CloseHome();
            _window.AppWindow.Resize(width);
            if (saved is not null) await workspace.DeleteWorkspaceProfileAsync(saved.Id);
            await SyncPair.SaveAsync(service, pair, remove: true);
            await settings.SaveAsync(service);
            await workspace.ApplyLayoutAsync(user);
        }
    }

    private async Task SmokeCommandPaletteAsync(string root, List<object> results)
    {
        Task WaitForPaletteAsync(Func<bool> condition, string stage) => SmokeWaitWithinAsync(
            () => Task.FromResult(condition()), TimeSpan.FromSeconds(5),
            () => $"{stage}. Focus {FocusManager.GetFocusedElement(_window.Content.XamlRoot)?.GetType().Name}, " +
                $"query {_commands.CommandPaletteInput.Text}, {_commands.PaletteCommands.Count} commands, selected {_commands.CommandPaletteList.SelectedIndex}, " +
                $"first {_commands.PaletteCommands.FirstOrDefault()?.Id}");
        var scale = _window.Content.XamlRoot.RasterizationScale;
        _window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32((int)(510 * scale), (int)(455 * scale)));
        await Task.Delay(250);
        _navigation.OmnibarInput.Focus(FocusState.Keyboard);
        await WaitForPaletteAsync(() => ReferenceEquals(FocusManager.GetFocusedElement(_window.Content.XamlRoot), _navigation.OmnibarInput), "address focus");
        _commands.OpenCommandPalette("folder sync");
        await WaitForPaletteAsync(() => _commands.CommandPaletteList.SelectedItem is AppCommand { Id: "sync-folders" }
            && _commands.CommandPalettePanel.ActualWidth > 0, "command words in either order");
        SmokeAssert(_commands.CommandPalettePanel.ActualWidth <= _layout.RootGrid.ActualWidth - 30 &&
            _commands.CommandPalettePanel.ActualHeight <= _layout.RootGrid.ActualHeight - 70, "The palette overflows a compact window.");
        _commands.CommandPaletteInput.Text = "no-match-7734";
        await WaitForPaletteAsync(() => _commands.CommandPaletteEmpty.Visibility == Visibility.Visible
            && _commands.CommandPaletteList.SelectedItem is null, "empty command palette");
        _commands.CommandPaletteInput.Text = "Ctrl+Shift+F";
        await WaitForPaletteAsync(() => _commands.CommandPaletteList.SelectedItem is AppCommand { Id: "search-everywhere" }, "command by shortcut");
        _commands.CommandPaletteInput.Text = "folder";
        await WaitForPaletteAsync(() => _commands.CommandPaletteList.Items.Count > 2, "command list");
        await SmokePressKeyAsync(_commands.CommandPaletteInput, SmokeVkDown, "the command palette");
        await WaitForPaletteAsync(() => _commands.CommandPaletteList.SelectedIndex == 1, "second command selected");
        await Task.Delay(220);
        await SmokeCaptureAsync(_layout.RootGrid, Path.Combine(root, "command-palette.png"));
        await SmokePressKeyAsync(_commands.CommandPaletteInput, SmokeVkEscape, "the command palette");
        await WaitForPaletteAsync(() => !_commands.CommandPaletteOpen && ReferenceEquals(FocusManager.GetFocusedElement(_window.Content.XamlRoot), _navigation.OmnibarInput),
            "focus restored after Escape");
        results.Add(new { scenario = "command-palette", width = _layout.RootGrid.ActualWidth, height = _layout.RootGrid.ActualHeight, focusRestored = true });
    }
}
#endif
