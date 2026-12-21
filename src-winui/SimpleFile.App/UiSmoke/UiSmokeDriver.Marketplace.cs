#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.PluginHost;
using SimpleFile.PluginHost.Discovery;
using SimpleFile.PluginHost.Install;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private async Task SmokeMarketplaceAsync(string root, List<object> results)
    {
        var manager = _pluginUi.Plugins!;
        var installRoot = Path.Combine(root, "app", "plugins");
        var folder = PluginDiscovery.PackageRoot();
        SmokeAssert(PathRules.PathsEqual(installRoot, PluginDiscovery.InstallRoot()), "Use a private app copy inside the marked fixture.");
        var local = Environment.GetEnvironmentVariable(PluginDiscovery.PackageRootVariable) is not null;
        SmokeAssert(PathRules.PathsEqual(local ? Path.Combine(root, "profile", "plugins") : installRoot, folder),
            "Package installs must use the expected disposable project folder.");
        var sample = Directory.CreateDirectory(Path.Combine(root, "Samples")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sample, "Studio.txt"), "First \r\nSecond\nLast");
        var workspace = _session.Workspace!;
        workspace.ActivatePane(PaneId.Primary);
        await workspace.NavigatePaneAsync(PaneId.Primary, sample);
        await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 1, "marketplace sample");
        _selection.SelectAllActiveFileList();
        await SmokeWaitAsync(() => _selection.SelectedPaths is { Length: 1 }, "marketplace sample selected");
        static Button Primary(ContentDialog dialog) => SmokeDescendants<Button>(dialog).First(b => b.Name == "PrimaryButton");

        async Task Exercise(string id, string title, string command, string expected, bool decline)
        {
            SmokeAssert(!Directory.Exists(Path.Combine(folder, id)), "Use a new disposable plugins folder.");
            var browsing = _commands.RunAppCommandAsync("plugin-marketplace");
            const string browserTitle = "Plugin marketplace";
            var store = await SmokeOpenDialogAsync(_window.Content.XamlRoot, browserTitle);
            var list = (ListView)store.FindName("Catalog");
            await SmokeWaitAsync(() => list.Items.Count >= 3 && store.IsPrimaryButtonEnabled, "local marketplace");
            var item = list.Items.OfType<MarketplaceItem>().Single(match => match.Manifest?.Id == id);
            SmokeAssert(item.CanInstall && !item.IsBundled && !item.Unavailable, "Package cannot be installed.");
            list.SelectedItem = item;
            await Task.Delay(550);
            await SmokeCaptureAsync(store, Path.Combine(root, $"marketplace-{command}.png"));
            ((TextBox)store.FindName("Query")).Text = title.ToLowerInvariant();
            await SmokeWaitAsync(() => list.Items.Count == 1, "case-insensitive plugin search");
            SmokeInvoke(Primary(store));
            await SmokeWaitAsync(() => store.PrimaryButtonText.Contains("Review", StringComparison.Ordinal) && store.IsPrimaryButtonEnabled,
                "package install and rescan");
            PluginRecord Record() => manager.Plugins.Single(record => record.Id == id);
            SmokeAssert(Record().State == PluginState.NeedsConsent, "Package executed without approval.");
            SmokeAssert(File.Exists(Path.Combine(folder, id, "plugin.json")) && (!local || !Directory.Exists(Path.Combine(installRoot, id))),
                "Package did not stay in its installation root.");
            await Task.Delay(520);
            SmokeInvoke(Primary(store));
            var consent = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Enable plugin?");
            if (decline)
            {
                await Task.Delay(550);
                SmokeCloseDialog(consent);
                await browsing;
                SmokeAssert(Record().State == PluginState.NeedsConsent, "Declining consent enabled the plugin.");
                browsing = _pluginUi.ShowMarketplaceAsync();
                store = await SmokeOpenDialogAsync(_window.Content.XamlRoot, browserTitle);
                list = (ListView)store.FindName("Catalog");
                await SmokeWaitAsync(() => list.Items.Count >= 3 && store.IsPrimaryButtonEnabled, "browse installed");
                ((ComboBox)store.FindName("Filter")).SelectedIndex = 2;
                list.SelectedItem = list.Items.OfType<MarketplaceItem>().Single(i => i.Manifest?.Id == id);
                await Task.Delay(560);
                SmokeInvoke(Primary(store));
                consent = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Enable plugin?");
            }
            await Task.Delay(580);
            SmokeInvoke(Primary(consent));
            await browsing;
            SmokeAssert(Record().State == PluginState.Enabled, "Approval was lost.");
            if (command == "suggest") await SmokeAutoTaggerAsync(root, id, results);
            else
            {
                var running = _commands.RunAppCommandAsync($"plugin:{id}:{command}");
                var output = await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
                await Task.Delay(540);
                SmokeAssert(SmokeDescendants<TextBlock>(output).Any(label => label.Text.Contains(expected, StringComparison.Ordinal)),
                    $"Incorrect {title} report.");
                await SmokeCaptureAsync(output, Path.Combine(root, $"marketplace-{command}-result.png"));
                SmokeCloseDialog(output);
                await running;
            }
            await manager.DisableAsync(id, default);
            await manager.RemovePackageAsync(Record().Discovered.Folder, folder, default);
            SmokeAssert(!Directory.Exists(Path.Combine(folder, id)) && manager.Plugins.All(rec => rec.Id != id), "Removal failed.");
            results.Add(new { scenario = "marketplace-install-review-run-remove", id, decline, title, local, passed = true });
        }

        await Exercise("com.sumafile.textinspector", "Text inspector", "inspect", "1 CRLF", true);
        await Exercise("com.sumafile.filemix", "File mix", "summarize", ".txt", false);
        await Exercise("com.sumafile.intelligentautotagger", "Intelligent Auto-Tagger", "suggest", "", true);
    }
}
#endif
