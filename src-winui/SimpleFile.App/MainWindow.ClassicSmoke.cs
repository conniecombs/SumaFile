#if SUMAFILE_PILOT_DESKTOP
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.Graphics;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    // Only the development build exposes this offscreen probe. It loads the
    // real window and flyouts. Only the load test starts a local file service.
    internal void RunClassicMenuSmoke()
    {
        Activated -= OnActivated;
        Closed -= OnClosed;
        AppWindow.Closing -= FinishQueueOnClosing;
        AppWindow.Move(new PointInt32(-30000, -30000));
        RootGrid.Loaded += CheckClassicMenu;
        AppWindow.Show(false);
    }

    private async void CheckClassicMenu(object sender, RoutedEventArgs args)
    {
        RootGrid.Loaded -= CheckClassicMenu;
        var report = Path.Combine(AppContext.BaseDirectory, "..", "menu-" + Guid.NewGuid().ToString("N") + ".json");
        var times = new List<double>();
        var rows = new Dictionary<string, string[]>();
        MenuLayoutProbe.Layout[]? layouts = null;
        Dictionary<string, int>? contextRows = null;
        MenuProbe.Sample[]? load = null;
        MenuPluginProbe.Report? manifests = null;
        string? failure = null;
        try
        {
            await using var backend = new BackendSession { PreloadShellLocations = false };
            _workspace = new ExplorerWorkspace(backend);
            _workspace.Primary.Path = AppContext.BaseDirectory;
            ApplyCommandSurfaceLayout();
            await Task.Delay(250);
            var view = _classicMenu ?? throw new InvalidOperationException("Missing classic menu.");
            var headings = view.Children.OfType<StackPanel>().Single();
            var buttons = headings.Children.OfType<Button>().ToArray();
            Require(buttons.Select(b => b.Content as string).SequenceEqual(ClassicMenuChrome.Headings), "Headings");
            Require(!PrimaryMoreButton.IsLoaded || PrimaryMoreButton.Visibility == Visibility.Collapsed, "More");
            Require(PrimaryActionsHost.Children.SequenceEqual(new UIElement[] { DualPaneButton, PrimaryViewButton }), "Navigation");
            Require(ClassicMenuEntry("settings") is { IsEnabled: true }, "Edit settings");
            Require(ClassicMenuEntry("selection.all") is { IsEnabled: true, KeyboardAcceleratorTextOverride: "Ctrl+A" },
                "Edit select all");
            Require(ClassicMenuEntry("delete") is { IsEnabled: false }, "Empty selection");
            Require(ClassicMenuEntry("view-options") != null && ClassicMenuEntry("new:empty") != null, "Flyouts");
            foreach (var theme in new[] { ElementTheme.Light, ElementTheme.Dark })
            {
                RootGrid.RequestedTheme = theme;
                await Task.Delay(100);
                foreach (var button in buttons)
                {
                    var menu = (MenuFlyout)button.Flyout;
                    var start = Stopwatch.GetTimestamp();
                    menu.ShowAt(button);
                    for (var i = 0; !menu.IsOpen && i < 100; i++) await Task.Delay(10);
                    times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                    Require(menu.IsOpen && menu.Items.Count != 0, $"Opening {button.Content}");
                    CheckItems(menu.Items);
                    MenuLayoutProbe.CheckRows(rows, (string)button.Content, menu.Items);
                    menu.Hide();
                    await Task.Delay(100);
                }
            }
            AppWindow.Resize(new SizeInt32(520, 740));
            await Task.Delay(300);
            Require(headings.Visibility == Visibility.Collapsed, "Compact strip");
            var compact = view.Children.OfType<Button>().Single(b => b.Content as string == "Menu");
            var flyout = (MenuFlyout)compact.Flyout;
            flyout.ShowAt(compact);
            await Task.Delay(150);
            Require(flyout.Items.OfType<MenuFlyoutSubItem>().Count() == 8, "Compact headings");
            CheckItems(flyout.Items);
            foreach (var heading in flyout.Items.OfType<MenuFlyoutSubItem>())
                MenuLayoutProbe.CheckRows(rows, heading.Text, heading.Items);
            Require(rows.Keys.SequenceEqual(ClassicMenuChrome.Headings), "Matching menu headings");
            Require(flyout.Items.Select(item => item.AccessKey).SequenceEqual(buttons.Select(button => button.AccessKey)),
                "Compact access keys");
            flyout.Hide();
            AppWindow.Resize(new SizeInt32(1440, 900));
            await Task.Delay(300);
            Require(headings.Visibility == Visibility.Visible, "Expanded strip");
            layouts = await MenuLayoutProbe.RunAsync(view, PrimaryViewButton, WorkspaceProfileButton);
            contextRows = await ContextMenuProbe.RunAsync(buttons[0], PopulateContextItems, CreateColumnsFlyout,
                _workspace.ColumnsFor(PaneId.Primary));
            if (Environment.GetEnvironmentVariable("SUMAFILE_MENU_LOAD") == "1")
            {
                PrimaryDetailsFileList.Visibility = Visibility.Collapsed;
                PrimaryFileList.Visibility = Visibility.Visible;
                var plugins = Environment.GetEnvironmentVariable("SUMAFILE_MENU_MANIFESTS") == "1"
                    ? new MenuPluginProbe(_pluginIntegration, CaptureClassicMenu) : null;
                try
                {
                    load = await new MenuProbe(PrimaryFileList, _workspace.Primary, buttons, Palette,
                        SetStatusText, plugins).RunAsync(backend);
                    if (plugins is not null) manifests = await plugins.FinishAsync();
                }
                finally
                {
                    if (plugins is not null) await _pluginIntegration.DisposePluginsAsync();
                }
            }
        }
        catch (Exception error)
        {
            failure = error.ToString();
        }
        finally
        {
            _workspace = null;
            using var file = File.Open(report, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, new { passed = failure is null, failure, openMilliseconds = times, rows, contextRows, layouts, load, manifests });
            file.Flush(true);
            Close();
        }

        static void CheckItems(IList<MenuFlyoutItemBase> items)
        {
            var tips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (item is MenuFlyoutSeparator) continue;
                Require(!string.IsNullOrEmpty(AutomationProperties.GetName(item)), "Accessible menu item");
                Require(item.AccessKey is { Length: > 0 } key && tips.Add(key), "Unique menu access key");
                if (item is MenuFlyoutSubItem sub) CheckItems(sub.Items);
                else Require(item.Tag is ClassicMenuInvocation, "Command binding");
            }
        }

        static void Require(bool satisfied, string name)
        {
            if (!satisfied) throw new InvalidOperationException("Menu check failed: " + name);
        }
    }
}
#endif
