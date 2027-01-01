#if DEBUG
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.PluginHost;
using SimpleFile.PluginHost.Discovery;
using SimpleFile.PluginHost.Install;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    private sealed record SmokePackage(string Id, string Title, string Command, string Expected, bool Decline);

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
        async Task SelectSample()
        {
            workspace.ActivatePane(PaneId.Primary);
            await workspace.NavigatePaneAsync(PaneId.Primary, sample);
            await SmokeWaitAsync(() => _panes.PrimaryFiles.Count == 1, "marketplace sample");
            _selection.SelectAllActiveFileList();
            await SmokeWaitAsync(() => _selection.SelectedPaths is { Length: 1 }, "marketplace sample selected");
        }
        static Button Primary(ContentDialog dialog) => SmokeDescendants<Button>(dialog).First(b => b.Name == "PrimaryButton");

        async Task RunReport(SmokePackage package, bool capture = false)
        {
            var running = _commands.RunAppCommandAsync($"plugin:{package.Id}:{package.Command}");
            var output = await SmokeOpenDialogAsync(_window.Content.XamlRoot, package.Title);
            await Task.Delay(540);
            SmokeAssert(SmokeDescendants<TextBlock>(output).Any(label => label.Text.Contains(package.Expected, StringComparison.Ordinal)),
                $"Incorrect {package.Title} report.");
            if (capture) await SmokeCaptureAsync(output, Path.Combine(root, $"marketplace-{package.Command}-result.png"));
            SmokeCloseDialog(output);
            await running;
        }

        async Task InstallAndRun(SmokePackage package)
        {
            var (id, title, command, _, decline) = package;
            SmokeAssert(!Directory.Exists(Path.Combine(folder, id)), "Use a new disposable plugins folder.");
            var browsing = _commands.RunAppCommandAsync("plugin-marketplace");
            const string browserTitle = "Plugin marketplace";
            var store = await SmokeOpenDialogAsync(_window.Content.XamlRoot, browserTitle);
            var list = (ListView)store.FindName("Catalog");
            await SmokeWaitAsync(() => list.Items.Count >= 3, "local marketplace");
            var item = list.Items.OfType<MarketplaceItem>().Single(match => match.Manifest?.Id == id);
            SmokeAssert(item.CanInstall && !item.IsBundled && !item.Unavailable, "Package cannot be installed.");
            list.SelectedItem = item;
            await SmokeWaitAsync(() => store.IsPrimaryButtonEnabled, $"install {id}");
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
                await SmokeWaitAsync(() => list.Items.Count >= 3, "browse installed");
                ((ComboBox)store.FindName("Filter")).SelectedIndex = 2;
                list.SelectedItem = list.Items.OfType<MarketplaceItem>().Single(i => i.Manifest?.Id == id);
                await SmokeWaitAsync(() => store.IsPrimaryButtonEnabled, $"review {id}");
                await Task.Delay(560);
                SmokeInvoke(Primary(store));
                consent = await SmokeOpenDialogAsync(_window.Content.XamlRoot, "Enable plugin?");
            }
            await Task.Delay(580);
            SmokeInvoke(Primary(consent));
            await browsing;
            SmokeAssert(Record().State == PluginState.Enabled, "Approval was lost.");
            await SmokeWaitAsync(() => AppCommandCatalog.All.Any(c => c.Id == PluginManager.HostCommandId(id, command)), $"register {id}");
            if (command == "suggest") await SmokeAutoTaggerAsync(root, id, results);
            else await RunReport(package, capture: true);
        }

        var inspector = new SmokePackage("com.sumafile.textinspector", "Text inspector", "inspect", "1 CRLF", true);
        var mix = new SmokePackage("com.sumafile.filemix", "File mix", "summarize", ".txt", false);
        var tagger = new SmokePackage("com.sumafile.intelligentautotagger", "Intelligent Auto-Tagger", "suggest", "", true);
        var ids = new[] { SevenZipPluginId, SmokeGitId, SmokeRemoteId, inspector.Id, mix.Id, tagger.Id };
        PluginRecord Find(string id) => manager.Plugins.Single(record => record.Id == id);
        void ConfirmStandalone(string id)
        {
            SmokeAssert(manager.EnabledPlugins.Single().Id == id, $"Expected only {id} to be active.");
            results.Add(new { scenario = "plugin-standalone", id, passed = true });
        }

        // Exercise each plugin with every other provider switched off or absent.
        await SelectSample();
        await manager.DisableAsync(SmokeGitId, default);
        await manager.DisableAsync(SmokeRemoteId, default);
        await SmokeWaitWithinAsync(
            async () => await SmokeSevenZipRowAsync(workspace.FileOps!) is { Engine: SevenZipEngine, CanList: true, CanExtract: true },
            TimeSpan.FromSeconds(15), () => "7-Zip did not serve archive capabilities on its own.");
        ConfirmStandalone(SevenZipPluginId);
        await manager.DisableAsync(SevenZipPluginId, default);
        await manager.EnableAsync(SmokeGitId, default);
        await SmokeWaitAsync(() => Find(SmokeGitId).BackendRunning && AppCommandCatalog.All.Any(c => c.Id == SmokeGitPanelCommand),
            "standalone Git backend and commands");
        SmokeGitAssertPaletteCommands("With only Git enabled");
        ConfirmStandalone(SmokeGitId);
        await manager.DisableAsync(SmokeGitId, default);
        await manager.EnableAsync(SmokeRemoteId, default);
        await SmokeWaitAsync(() => AppCommandCatalog.All.Any(c => c.Id == SmokeRemoteManagerCommand), "standalone Remote command");
        var (remote, _) = await SmokeRemoteOpenManagerAsync(() => _commands.RunAppCommandAsync(SmokeRemoteManagerCommand), SmokeRemoteManagerCommand);
        await SmokeRemoteCloseManagerAsync(remote);
        ConfirmStandalone(SmokeRemoteId);
        await manager.DisableAsync(SmokeRemoteId, default);

        foreach (var package in new[] { inspector, mix, tagger })
        {
            await InstallAndRun(package);
            ConfirmStandalone(package.Id);
            await manager.DisableAsync(package.Id, default);
        }
        foreach (var id in ids) await manager.EnableAsync(id, default);
        await SelectSample(); // The model-backed Auto-Tagger scenario navigates to Photos.

        var commands = ids.SelectMany(id => Find(id).Discovered.Manifest!.Contributions.Commands
            .Select(command => (id, hostId: PluginManager.HostCommandId(id, command.Id)))).ToArray();
        Task WaitForCommands()
        {
            // Changes are dispatched to WinUI after the manager updates its records.
            var enabled = manager.EnabledPlugins.Select(record => record.Id).ToHashSet();
            return SmokeWaitAsync(() => commands.All(command =>
                AppCommandCatalog.All.Any(c => c.Id == command.hostId) == enabled.Contains(command.id)), "plugin command catalog");
        }
        Task WaitForStartup() => SmokeWaitAsync(() => Find(SevenZipPluginId).BackendRunning && Find(SmokeGitId).BackendRunning,
            "7-Zip and Git backends");
        await WaitForStartup();
        await WaitForCommands();

        // An unchanged enabled peer must keep its live runtime across disable, rescan and re-enable.
        foreach (var id in ids)
        {
            SmokeAssert(ids.All(key => Find(key).State == PluginState.Enabled), $"Incomplete plugin set before disabling {id}.");
            var peers = ids.Where(key => key != id).Select(Find).Select(record => (record, record.Epoch, record.BackendRunning)).ToArray();
            void CheckPeers()
            {
                foreach (var (peer, epoch, running) in peers)
                    SmokeAssert(ReferenceEquals(Find(peer.Id), peer) && peer.Epoch == epoch && peer.State == PluginState.Enabled
                        && (!running || peer.BackendRunning), $"Changing {id} interrupted {peer.Id}.");
            }
            await manager.DisableAsync(id, default);
            await manager.RescanAsync(default);
            SmokeAssert(Find(id) is { State: PluginState.Disabled, BackendRunning: false }, $"{id} did not stay disabled.");
            await WaitForCommands();
            CheckPeers();
            var report = id == inspector.Id ? mix : inspector;
            await RunReport(report);
            await manager.EnableAsync(id, default);
            await WaitForStartup();
            await WaitForCommands();
            SmokeAssert(Find(id).State == PluginState.Enabled, $"{id} failed to re-enable.");
            CheckPeers();
            results.Add(new { scenario = "plugin-independent-disable", id, peers = peers.Length, report = report.Id, passed = true });
        }

        // Reverse the report removal order in the project-root run so both must work without their sibling.
        var survivor = local ? inspector : mix;
        foreach (var package in new[] { tagger, local ? mix : inspector, survivor })
        {
            var (id, title, _, _, decline) = package;
            var peers = manager.EnabledPlugins.Where(record => record.Id != id).ToArray();
            await manager.DisableAsync(id, default);
            await manager.RemovePackageAsync(Find(id).Discovered.Folder, folder, default);
            await WaitForCommands();
            SmokeAssert(!Directory.Exists(Path.Combine(folder, id)) && manager.Plugins.All(rec => rec.Id != id), $"Removal failed for {id}.");
            SmokeAssert(peers.All(peer => manager.EnabledPlugins.Contains(peer)), $"Removing {id} interrupted another plugin.");
            if (package != survivor) await RunReport(survivor);
            results.Add(new { scenario = "marketplace-install-review-run-remove", id, decline, title, local, passed = true });
        }
    }
}
#endif
