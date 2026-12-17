#if DEBUG
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeIndexedSearchAsync(string root, List<object> results)
    {
        SmokeAssert(SmokeIsUnder(SumaFilePaths.DataDirectory, root), "Index smoke requires an isolated profile.");
        var location = Directory.CreateDirectory(Path.Combine(root, "Field notes", "Canyon trip")).FullName;
        var favorites = Directory.CreateDirectory(Path.Combine(location, "Favorites")).FullName;
        var target = Path.Combine(favorites, "Canyon at sunset.jpg");
        var names = new[] { "Canyon overlook.jpg", "Canyon layers.png", "Canyon itinerary.txt", "Canyon.tmp" };
        foreach (var name in names) await File.WriteAllTextAsync(Path.Combine(location, name), "Example");
        await File.WriteAllTextAsync(target, "Example photo entry");
        var show = _searchUi.FindEverywhereAsync("", choose: () => Task.FromResult<string?>(location), showLocations: true);
        var dialog = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Search everywhere");
        T Get<T>(string name) where T : class => (T)dialog.FindName(name);
        var resultsView = Get<ListView>("Results");
        var query = Get<TextBox>("Query");
        var status = Get<TextBlock>("IndexStatus");
        var sources = Get<Expander>("Sources");
        try
        {
            Get<ToggleButton>("WindowsToggle").IsChecked = false;
            Get<CheckBox>("Live").IsChecked = true;
            Get<TextBox>("Exclusions").Text = "*.tmp";
            SmokeInvoke(Get<Button>("Add"));
            await SmokeWaitWithinAsync(() => Task.FromResult(Get<ComboBox>("Locations").SelectedIndex >= 0
                && Get<Button>("RefreshIndex").IsEnabled), TimeSpan.FromSeconds(15), () => "Index failed. " + status.Text);
            await Task.Delay(300);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "search-sources.png"));
            sources.IsExpanded = false;
            query.Text = "Canyon";
            await SmokeWaitWithinAsync(() => Task.FromResult(resultsView.Items.Count == 4), TimeSpan.FromSeconds(6),
                () => $"{resultsView.Items.Count} results, {Get<TextBlock>("Summary").Text}");
            Get<ToggleButton>("FilterToggle").IsChecked = true;
            Get<TextBox>("Extension").Text = "jpg";
            await SmokeWaitWithinAsync(() => Task.FromResult(resultsView.Items.Count == 2), TimeSpan.FromSeconds(5),
                () => $"Extension filter failed. {Get<TextBlock>("Summary").Text}, {Get<TextBlock>("FiltersLabel").Text}");
            Get<TextBox>("Extension").Text = "png";
            await SmokeWaitWithinAsync(() => Task.FromResult(resultsView.Items.Count == 1), TimeSpan.FromSeconds(5),
                () => $"Second filter failed. {Get<TextBlock>("Summary").Text}");
            Get<TextBox>("Extension").Text = "jpg";
            await SmokeWaitAsync(() => resultsView.Items.Count == 2, "restoring JPG filter");
            resultsView.SelectedItem = resultsView.Items.OfType<FileNameHit>().Single(item => item.Path == target);
            await Task.Delay(300);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "search-everywhere.png"));
            SmokeInvoke(SmokeDescendants<Button>(dialog).Single(b => b.Name == "PrimaryButton"));
            await show;
            await SmokeWaitAsync(() => _selection.SelectedPaths is [var hit] && hit == target, "show in folder");
            SmokeAssert(_session.Workspace!.FilterQuery.Length == 0, "Reveal changed the filter.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var windows = "available";
            try
            {
                var options = new SearchOptions { MaxResults = 5 };
                await WindowsSearchService.SearchFileNamesAsync("sumafile-index-test-no-match-8128", options, timeout.Token);
                SmokeAssert(options.Coverage is not null, "Windows index returned no coverage.");
            }
            catch (IndexSearchUnavailableException ex)
            {
                windows = "unavailable";
                results.Add(new { scenario = "windows-provider", code = ex.InnerException?.HResult.ToString("X8"),
                    type = ex.InnerException?.GetType().Name, reason = ex.InnerException?.Message,
                    operation = ex.InnerException?.StackTrace?.Split('\n').FirstOrDefault() });
            }
            results.Add(new { scenario = "index-add-filter-reveal", original = 4, filtered = 2, windows });
            var before = _window.AppWindow.Size;
            var scale = _window.Content.XamlRoot.RasterizationScale;
            try
            {
                foreach (var (width, height, locations) in new[] { (1000, 740, true), (800, 660, false), (720, 600, true), (690, 570, false) })
                {
                    _window.AppWindow.Resize(new global::Windows.Graphics.SizeInt32((int)(width * scale), (int)(height * scale)));
                    await Task.Delay(200);
                    var resize = _searchUi.FindEverywhereAsync("", showLocations: locations);
                    var opened = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Search everywhere");
                    ((ToggleButton)opened.FindName("WindowsToggle")).IsChecked = false;
                    if (!locations)
                    {
                        ((ToggleButton)opened.FindName("FilterToggle")).IsChecked = true;
                        ((TextBox)opened.FindName("Query")).Text = "Canyon";
                        await SmokeWaitAsync(() => ((ListView)opened.FindName("Results")).Items.Count == 4, "compact matches");
                    }
                    await Task.Delay(650);
                    await SmokeCaptureAsync(opened, Path.Combine(root, $"search-{width}.png"));
                    if (width == 720)
                    {
                        var roots = (ComboBox)opened.FindName("Locations");
                        var skip = (TextBox)opened.FindName("Exclusions");
                        SmokeAssert(roots.SelectedItem?.ToString()?.Contains("Canyon trip") == true
                            && AutomationProperties.GetHelpText(roots) == location, "The compact caption lost the folder.");
                        skip.Text = "*.tmp; local-edit";
                        _window.AppWindow.Resize(before);
                        await SmokeWaitAsync(() => ((Grid)opened.FindName("Body")).ActualWidth > 670, "index panel grew with the window");
                        SmokeAssert(skip.Text == "*.tmp; local-edit" && AutomationProperties.GetHelpText(roots) == location,
                            "Resizing the index panel lost the edited patterns or changed the location.");
                        var live = (CheckBox)opened.FindName("Live");
                        var toggle = (IToggleProvider)new CheckBoxAutomationPeer(live).GetPattern(PatternInterface.Toggle);
                        foreach (var enabled in new[] { false, true })
                        {
                            toggle.Toggle();
                            await SmokeWaitWithinAsync(async () => live.IsEnabled &&
                                (await Task.Run(_searchUi.NameCatalog.Locations)).Single().Live == enabled,
                                TimeSpan.FromSeconds(6), () => "Live updates did not toggle to " + enabled);
                            SmokeAssert(skip.Text == "*.tmp; local-edit" && live.IsChecked == enabled,
                                "Changing live updates lost the edited patterns or selected the wrong location.");
                        }
                        results.Add(new { scenario = "keep-unsaved-index-edits", width });
                    }
                    SmokeCloseDialog(opened);
                    await resize;
                }
            }
            finally { _window.AppWindow.Resize(before); }
        }
        finally
        {
            if (!show.IsCompleted) { dialog.Hide(); await show; }
            await _searchUi.NameMonitor.StopAsync();
            await Task.Run(() => _searchUi.NameCatalog.Remove(location));
        }
    }
}
#endif
