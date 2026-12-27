using SimpleFile.Core;
using SimpleFile.Core.Storage;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    // Match the ordinary service's WAL settings table and the actual v2
    // command layout. Use a synthetic panel, without loading a plugin or
    // changing any approval. The candidate only sees the profile digest.
    private sealed class SavedCommands
    {
        private const string Plugin = "example.inspector";
        private const string Pin = "plugin:example.inspector:show";
        private readonly string _hash;
        internal readonly string Database;

        internal SavedCommands(ProfileFixture f)
        {
            Database = Path.Combine(f.Profile, "metadata.db");
            Assert.False(File.Exists(Database));
            var layout = new CommandSurfaceLayout
            {
                ToolbarDisplayMode = "icons",
                PrimaryToolbar = [CommandSurfaceItem.Command("rename"), CommandSurfaceItem.Separator(),
                    CommandSurfaceItem.Command("copy-to-pane"), CommandSurfaceItem.Command(Pin)],
                OfferedPrimaryItems = [Pin], OfferedMenuItems = ["file|ctx-plugin-menu:" + Plugin],
            };
            layout.ContextMenus[ContextMenuLayout.File] = [ContextMenuLayoutEntry.PluginGroup(Plugin)];
            using (var db = new LocalDatabase(Database))
            {
                db.Execute("PRAGMA journal_mode=WAL; CREATE TABLE settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);");
                using var set = db.Prepare("INSERT INTO settings(key,value) VALUES(?,?)");
                set.Bind(1, CommandSurfaceLayout.SettingsKey).Bind(2, layout.ToJson()).Run();
                set.Bind(1, KeyboardShortcutMap.SettingsKey).Bind(2, KeyboardShortcutMap.WriteOverridesJson(
                    new Dictionary<string, List<string>> { ["file.rename"] = ["Ctrl+R"] })).Run();
            }
            _hash = Hash(Database);
            Check();
        }

        internal void Check()
        {
            Assert.Equal(_hash, Hash(Database));
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(Database)!, "metadata.db-*"));
            using var pin = FileRevision.OpenOrdinaryFile(Database);
            using var db = LocalDatabase.OpenCheckpoint(Database, default);
            string Get(string key)
            {
                using var read = db.Prepare("SELECT value FROM settings WHERE key=?");
                Assert.True(read.Bind(1, key).Read());
                return read.Text(0);
            }
            var layout = CommandSurfaceLayout.FromJson(Get(CommandSurfaceLayout.SettingsKey));
            var shortcuts = KeyboardShortcutMap.ReadOverridesJson(Get(KeyboardShortcutMap.SettingsKey));
            var baseline = layout.ToJson();
            Assert.Contains(Pin, layout.OfferedPrimaryItems);
            Assert.Contains("file|ctx-plugin-menu:" + Plugin, layout.OfferedMenuItems);
            Assert.Contains(layout.ContextMenus[ContextMenuLayout.File],
                row => row.Kind == ContextMenuLayoutEntry.PluginGroupKind && row.Id == Plugin);
            var commands = AppCommandCatalog.WithEffectiveShortcuts(AppCommandCatalog.BuiltIn, shortcuts).ToList();
            var actions = ToolbarActionCatalog.All.Where(item => item.PluginId is null).ToList();
            var panels = new List<PluginPanel>();
            ClassicMenuLayout Project(bool writable) => ClassicMenuLayout.Project(commands,
                new() { ConnectionName = "Remote", SelectionCount = 1 }, (_, _) => writable,
                new(layout, actions, panels, _ => true));

            Assert.DoesNotContain(Project(false).Toolbar, item => item.Action.Id == Pin);
            commands.Add(new(Pin, "Show inspector", "Example", "Alt+I"));
            actions.Add(new(Pin, "Inspector", "Example", "", Pin) { PluginId = Plugin, When = "singleFile" });
            panels.Add(new(Plugin, "inspect", "Inspector", "right", false, Pin, 1));
            var current = Project(true);
            Assert.Equal("icons", current.ToolbarDisplayMode);
            Assert.Equal(["rename", "copy-to-pane", Pin], current.Toolbar.Select(row => row.Action.Id));
            Assert.Equal("Ctrl+R", current.Toolbar[0].Command?.Shortcut);
            Assert.Equal("Upload to server", current.Toolbar[1].Command?.Label);
            Assert.True(current.Toolbar[1].SeparatorBefore);
            Assert.Equal(ClassicMenuAction.TogglePanel, current.Toolbar[2].Command?.Action);
            Assert.True(current.Toolbar[2].Command?.IsChecked);
            Assert.False(Project(false).Toolbar[0].Command?.Enabled);
            Assert.Equal(baseline, layout.ToJson());
        }
    }

    [Theory]
    [InlineData("future")]
    [InlineData("shortcuts")]
    [InlineData("sidecar")]
    [InlineData("trial")]
    [InlineData("committed")]
    [InlineData("backup")]
    public async Task ManagedTransactionJourneyFencesSettingsAndWorkspaceBackup(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var commands = new SavedCommands(f);
        var database = commands.Database;
        var backup = Path.Combine(f.Profile, PilotWorkspaceCheckpoint.FileName + ".bak");
        var unexpected = fault switch
        {
            "sidecar" => database + "-wal",
            "backup" => backup,
            _ => database,
        };
        if (fault is "future" or "shortcuts")
        {
            using var db = new LocalDatabase(database);
            using var update = db.Prepare("UPDATE settings SET value=? WHERE key=?");
            update.Bind(1, fault == "future" ? "{\"version\":99}" : "{")
                .Bind(2, fault == "future" ? CommandSurfaceLayout.SettingsKey : KeyboardShortcutMap.SettingsKey).Run();
        }
        if (fault == "sidecar") File.WriteAllText(unexpected, "unresolved journal");
        bool during = fault is "trial" or "committed" or "backup";
        var reachedTrial = false;
        string? digest = during ? null : Hash(unexpected);
        var result = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct,
            cut: phase =>
            {
                reachedTrial |= phase == PilotPhase.Trial;
                if (!during || phase != (fault == "committed" ? PilotPhase.Committed : PilotPhase.Trial)) return;
                if (fault == "backup") File.WriteAllText(backup, "newer checkpoint");
                else
                {
                    using var db = new LocalDatabase(database);
                    db.Execute("INSERT INTO settings VALUES('unrelated','newer preference');");
                }
                digest = Hash(unexpected);
            });
        Assert.Equal(during, reachedTrial);
        Assert.Equal(during ? PilotPhase.Rescue : PilotPhase.Deferred, result.Phase);
        Assert.Equal(!during, result.AllowsLaunch);
        Assert.NotNull(digest);
        Assert.Equal(digest, Hash(unexpected));
    }
}
