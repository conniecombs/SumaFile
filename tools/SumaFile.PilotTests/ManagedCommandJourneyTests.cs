using System.Text.Json;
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
                var workspace = new WorkspaceLayout { Primary = new() { Path = f.Profile } };
                set.Bind(1, WorkspaceLayout.SettingsKey).Bind(2, JsonSerializer.Serialize(workspace)).Run();
                var profiles = new WorkspaceProfilesDocument
                    { Profiles = [new() { Id = "local", Name = "Local", Layout = workspace }] };
                set.Bind(1, WorkspaceProfilesDocument.SettingsKey).Bind(2, profiles.ToJson()).Run();
                var legacy = new SavedWorkspaceLayoutsDocument
                    { Layouts = [new() { Id = "saved", Name = "Saved", Layout = workspace }] };
                set.Bind(1, SavedWorkspaceLayoutsDocument.SettingsKey).Bind(2, legacy.ToJson()).Run();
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

    [Fact]
    public async Task ManagedTransactionJourneyLeavesLegacyCommandsUnchanged()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var f = Assert.Single(setup.Profiles);
        var database = new SavedCommands(f).Database;
        const string toolbar = """{"version":1,"primaryToolbar":[{"id":"rename"},{"id":"plugin:absent:show"}]}""";
        const string bindings = """{"file.rename":"Ctrl+R"}""";
        using (var db = new LocalDatabase(database))
        {
            using var update = db.Prepare("UPDATE settings SET value=? WHERE key=?");
            update.Bind(1, toolbar).Bind(2, CommandSurfaceLayout.SettingsKey).Run();
            update.Bind(1, bindings).Bind(2, KeyboardShortcutMap.SettingsKey).Run();
        }
        var before = Hash(database);
        var state = await setup.Install.ActivateAsync(setup.Build, setup.Candidate, setup.Request(), setup.Ct);
        Assert.True(state.Phase == PilotPhase.Stable, state.Result);
        Assert.Equal(before, Hash(database));
        Assert.Empty(Directory.GetFiles(f.Profile, "metadata.db-*"));
    }

    [Theory]
    [InlineData("future")]
    [InlineData("workspace")]
    [InlineData("profiles")]
    [InlineData("legacy")]
    [InlineData("shortcuts")]
    [InlineData("toolbar")]
    [InlineData("entry")]
    [InlineData("submenu")]
    [InlineData("unknown")]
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
        var invalid = fault switch
        {
            "future" => """{"version":99}""",
            "workspace" => """{"version":3,"primary":{"path":"test"}}""",
            "profiles" => """{"version":1,"profiles":[{"id":"a","name":"x","layout":{"version":3,"primary":{"path":"test"}}}]}""",
            "legacy" => """{"version":1,"layouts":[null]}""",
            "toolbar" => """{"version":2,"primaryToolbar":null}""",
            "entry" => """{"version":2,"primaryToolbar":[null]}""",
            "submenu" => """{"version":2,"contextMenus":{"file":[{"kind":"submenu","children":[null]}]}}""",
            "unknown" => """{"version":2,"futureItems":["rename"]}""",
            "shortcuts" => "{",
            _ => null,
        };
        if (invalid is not null)
        {
            using var db = new LocalDatabase(database);
            using var update = db.Prepare("UPDATE settings SET value=? WHERE key=?");
            var key = fault switch
            {
                "shortcuts" => KeyboardShortcutMap.SettingsKey,
                "workspace" => WorkspaceLayout.SettingsKey,
                "profiles" => WorkspaceProfilesDocument.SettingsKey,
                "legacy" => SavedWorkspaceLayoutsDocument.SettingsKey,
                _ => CommandSurfaceLayout.SettingsKey,
            };
            update.Bind(1, invalid).Bind(2, key).Run();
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
