using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using SimpleFile.Ipc;
using SimpleFile.PluginHost;

namespace SimpleFile.App;

// The pilot gets a private catalog of manifests. It has neither executable
// plugin files nor a startup path that activates providers or backends.
internal sealed partial class PluginIntegrationController
{
    internal async Task DiscoverMenuCatalogAsync(ISimpleFileIpc client)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "menu-manifests"));
        var state = Directory.CreateTempSubdirectory("sf-menu-plugins-");
        var approvals = Path.Combine(state.FullName, "approvals.json");
        var pending = new PendingPluginScan([root], approvals, root,
            Task.Run<PreparedScan?>(() => PluginManager.PrepareScan([root], root, approvals)));
        _pluginCts = new CancellationTokenSource();
        var manager = CreatePluginManager(new FileOperationService(client), pending, _pluginCts);
        _plugins = manager;
        await manager.DiscoverAsync(await pending.Scan, startBackends: false, Token);
        ApplyCommandContributions(manager.EnabledPlugins);
    }

    internal async Task DisableMenuPluginAsync(string id)
    {
        var manager = Manager ?? throw new InvalidOperationException("Missing menu manager.");
        await manager.DisableAsync(id, Token);
        ApplyCommandContributions(manager.EnabledPlugins);
    }
}

internal sealed class MenuPluginProbe(PluginIntegrationController plugins, Func<ClassicMenuSnapshot?> capture)
{
    internal sealed record Manifest(string Id, string Version, string Sha256, int Commands);
    internal sealed record Report(Manifest[] Manifests, int MenuVisits, int PaletteVisits, string RetiredCommand);
    private readonly Dictionary<string, string> _labels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _owners = new(StringComparer.Ordinal);
    private Manifest[] _manifests = [];
    private int _menus;
    private int _palettes;

    internal async Task StartAsync(ISimpleFileIpc client)
    {
        await plugins.DiscoverMenuCatalogAsync(client);
        _manifests = plugins.Manager!.EnabledPlugins.OrderBy(p => p.Id, StringComparer.Ordinal).Select(plugin =>
        {
            if (!plugin.IsBundledId || plugin.BackendRunning ||
                plugin.Discovered is not { Manifest: { } manifest, ManifestHash: { } hash })
                throw new IOException("Expected a bundled manifest without a runtime.");
            if (manifest.Contributions.Commands.Count != 0) _owners.Add(plugin.Id, manifest.Name);
            foreach (var command in manifest.Contributions.Commands)
                _labels.Add(PluginManager.HostCommandId(plugin.Id, command.Id), command.Label);
            return new Manifest(plugin.Id, manifest.Version, hash, manifest.Contributions.Commands.Count);
        }).ToArray();
        if (!_manifests.Select(m => m.Id).SequenceEqual(
                ["com.sumafile.git", "com.sumafile.remote", "com.sumafile.sevenzip"]) ||
            _manifests[0].Commands == 0 || _manifests[1].Commands == 0)
            throw new IOException("Missing bundled plugin menu contributions.");
    }

    internal void CheckMenu(MenuFlyout menu)
    {
        var groups = menu.Items.OfType<MenuFlyoutSubItem>()
            .Where(group => AutomationProperties.GetAutomationId(group) != "Classic.Group.Pinned")
            .ToDictionary(AutomationProperties.GetAutomationId);
        if (groups.Count != _owners.Count || menu.Items.OfType<MenuFlyoutItem>()
            .Any(item => _labels.ContainsKey(((ClassicMenuInvocation)item.Tag).Item.Id)))
            throw new IOException("Expected one submenu per contributing plugin.");

        var entries = new List<(string Id, string Label)>();
        foreach (var (owner, name) in _owners)
        {
            if (!groups.TryGetValue("Classic.Group.Plugin." + owner, out var group) || group.Text != name)
                throw new IOException($"Missing plugin submenu for {owner}.");
            foreach (var item in group.Items.OfType<MenuFlyoutItem>())
            {
                var command = ((ClassicMenuInvocation)item.Tag).Item;
                if (!item.IsEnabled || command.IsPinned ||
                    !PluginManager.TryParseHostCommandId(command.Id, out var id, out _) || id != owner)
                    throw new IOException($"Unexpected command in {name}.");
                entries.Add((command.Id, item.Text));
            }
        }
        Check(entries);
        _menus++;
    }

    internal void CheckPalette(IReadOnlyList<AppCommand> commands)
    {
        Check(commands.Select(command => (command.Id, command.Label)));
        _palettes++;
    }

    private void Check(IEnumerable<(string Id, string Label)> entries)
    {
        var shown = entries.Where(item => _labels.ContainsKey(item.Id)).ToDictionary(item => item.Id, item => item.Label);
        if (shown.Count != _labels.Count || _labels.Any(pair => shown[pair.Key] != pair.Value))
            throw new IOException("A plugin command is missing, disabled or mislabeled.");
    }

    internal async Task<Report> FinishAsync()
    {
        const string git = "com.sumafile.git";
        var id = _labels.Keys.First(key => PluginManager.TryParseHostCommandId(key, out var owner, out _) && owner == git);
        var before = capture()?.Find(id, false);
        if (before is null || !before.CanDispatch(capture()?.Find(id, false)))
            throw new IOException("The plugin command was not available before disabling Git.");
        await plugins.DisableMenuPluginAsync(git);
        var after = capture() ?? throw new IOException("Missing menu snapshot.");
        var current = after.Find(id, false);
        if (before.CanDispatch(current) || current is not null ||
            plugins.Manager!.Plugins.Any(p => p.BackendRunning))
            throw new IOException("A retired Git command remained accessible.");
        return new(_manifests, _menus, _palettes, id);
    }
}
