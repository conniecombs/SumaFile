using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class WorkspaceSettingsStoreTests
{
    [Fact]
    public void SavedWorkspaceLayoutsDocument_SanitizesStoredLayouts()
    {
        var raw = """
            {
              "version": 99,
              "layouts": [
                {
                  "id": "",
                  "name": "  Code    review  ",
                  "createdAt": "0001-01-01T00:00:00+00:00",
                  "updatedAt": "0001-01-01T00:00:00+00:00",
                  "layout": {
                    "dualPaneEnabled": true,
                    "primary": { "path": "C:\\Work" }
                  },
                  "chrome": {
                    "keepFoldersOnTop": false,
                    "enableGitIntegration": false,
                    "progressQueueVisible": true,
                    "previewVisible": false,
                    "previewWidth": 2000,
                    "sidebarVisible": false,
                    "sidebarWidth": 20,
                    "dualPanePrimaryPercent": 5,
                    "dualPanePrimaryWidth": 40,
                    "columnPreset": "developer",
                    "visibleColumnIds": [ "name", "git", "name", "missing", " " ],
                    "columnWidths": { "name": 321 }
                  }
                },
                {
                  "id": "duplicate",
                  "name": "code review",
                  "layout": {}
                },
                {
                  "id": "blank",
                  "name": "   ",
                  "layout": {}
                }
              ]
            }
            """;

        var document = SavedWorkspaceLayoutsDocument.FromJson(raw);
        var saved = Assert.Single(document.Layouts);

        Assert.Equal(SavedWorkspaceLayoutsDocument.CurrentVersion, document.Version);
        Assert.NotEmpty(saved.Id);
        Assert.Equal("Code review", saved.Name);
        Assert.True(saved.Layout.DualPaneEnabled);
        Assert.Equal(@"C:\Work", saved.Layout.Primary.Path);
        Assert.NotNull(saved.Chrome);
        Assert.False(saved.Chrome!.KeepFoldersOnTop);
        Assert.True(saved.Chrome.ProgressQueueVisible);
        Assert.False(saved.Chrome.PreviewVisible);
        Assert.Equal(UiSettings.PreviewMaxWidth, saved.Chrome.PreviewWidth);
        Assert.False(saved.Chrome.SidebarVisible);
        Assert.Equal(UiSettings.SidebarMinWidth, saved.Chrome.SidebarWidth);
        Assert.Equal(UiSettings.DualPaneMinPercent, saved.Chrome.DualPanePrimaryPercent);
        Assert.Equal(UiSettings.FilePaneMinWidth, saved.Chrome.DualPanePrimaryWidth);
        Assert.Equal("developer", saved.Chrome.ColumnPreset);
        Assert.Equal(["name", "git"], saved.Chrome.VisibleColumnIds);
        Assert.Equal(321, saved.Chrome.ColumnWidths["name"]);
    }

    [Fact]
    public void WorkspaceProfilesDocument_SanitizesStoredProfilesAndTracksActiveBuiltIn()
    {
        var raw = """
            {
              "version": 99,
              "activeProfileId": "builtin-transfer",
              "profiles": [
                {
                  "id": "",
                  "name": "  Photo    triage  ",
                  "builtInId": "builtin-photos",
                  "sourceProfileId": " builtin-photos ",
                  "layout": {
                    "dualPaneEnabled": false,
                    "primary": { "path": "D:\\Photos", "view": "tiles", "iconSize": 192 }
                  },
                  "chrome": {
                    "columnPreset": "photo",
                    "visibleColumnIds": [ "name", "date", "missing" ]
                  }
                },
                {
                  "id": "duplicate",
                  "name": "photo triage",
                  "layout": {}
                }
              ]
            }
            """;

        var document = WorkspaceProfilesDocument.FromJson(raw);
        var saved = Assert.Single(document.Profiles);

        Assert.Equal(WorkspaceProfilesDocument.CurrentVersion, document.Version);
        Assert.Equal(WorkspaceProfileTemplates.TransferId, document.ActiveProfileId);
        Assert.NotEmpty(saved.Id);
        Assert.Equal("Photo triage", saved.Name);
        Assert.False(saved.IsBuiltIn);
        Assert.Equal(WorkspaceProfileTemplates.PhotosId, saved.SourceProfileId);
        Assert.Equal(@"D:\Photos", saved.Layout.Primary.Path);
        Assert.Equal("photo", saved.Chrome!.ColumnPreset);
        Assert.Equal(["name", "date"], saved.Chrome.VisibleColumnIds);
    }

    [Fact]
    public async Task SaveAndLoadAsync_RoundTripsVisibleColumnsAndLazyColumnModes()
    {
        var ipc = new ConfigurableIpc();
        var fileOps = new FileOperationService(ipc);
        var primary = new ColumnLayout();
        primary.RestoreVisibleIds(["name", "size", "dimensions", "created"]);
        var secondary = new ColumnLayout();
        secondary.RestoreVisibleIds(["name", "duration"]);
        var settings = new UiSettings
        {
            LazyColumnModes = new Dictionary<string, string>(StringComparer.Ordinal) { [LazyColumns.Dimensions] = LazyColumns.OnRequest },
        };

        await WorkspaceSettingsStore.SaveAsync(fileOps, settings, primary, secondary, false, [], [], CancellationToken.None);
        var state = await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None);

        Assert.Equal(["name", "size", "dimensions", "created"], state.Settings.VisibleColumns);
        Assert.Equal(["name", "duration"], state.Settings.SecondaryVisibleColumns);
        Assert.Equal(LazyColumns.OnRequest, LazyColumns.ModeFor(state.Settings.LazyColumnModes, LazyColumns.Dimensions));

        // The saved set wins over the preset; without one the preset applies.
        var controller = new FolderViewController();
        var (p, s) = (new ColumnLayout(), new ColumnLayout());
        controller.ApplyColumnSettings(state.Settings, p, s);
        Assert.Equal(["name", "size", "dimensions", "created"], p.VisibleIds);
        Assert.Equal(["name", "duration"], s.VisibleIds);
        state.Settings.VisibleColumns = [];
        state.Settings.SecondaryVisibleColumns = [];
        state.Settings.ColumnPreset = "developer";
        controller.ApplyColumnSettings(state.Settings, p, s);
        Assert.Equal(ColumnLayout.Presets["developer"], p.VisibleIds);
    }

    [Fact]
    public async Task SaveAndLoadAsync_RoundTripsSettingsPlacesAndColumnWidths()
    {
        var ipc = new ConfigurableIpc();
        var fileOps = new FileOperationService(ipc);
        var columns = new ColumnLayout();
        columns.ApplyPreset("developer");
        columns.Resize("name", 321);

        var settings = new UiSettings
        {
            Theme = "light",
            DefaultView = "tiles",
            DefaultIconSize = 95,
            ConfirmDelete = false,
            KeepFoldersOnTop = false,
            StartLocation = "custom",
            CustomPath = @"D:\Work",
            OpenInNewTab = true,
            ProgressQueueVisible = true,
            ShowFolderSizes = true,
            PreviewVisible = false,
            PreviewPinned = true,
            PreviewAutoCollapse = false,
            PreviewRenderHtml = true,
            PreviewVideoPlaybackEnabled = true,
            VideoThumbnailsUseGpu = false,
            ReadOnlineOnlyFiles = true,
            PreviewWidth = 2000,
            DualPanePrimaryPercent = 5,
            DualPanePrimaryWidth = 40,
            ColumnPreset = "developer",
            SecondaryColumnPreset = "developer",
            ShowQuickAccess = false,
            ShowFolderTree = true,
            ShowBookmarks = false,
            ShowRecentLocations = false,
            ShowSmartFolders = false,
            ShowTags = false,
            SidebarVisible = false,
            SidebarWidth = 900,
            QuickAccessCollapsed = true,
            MyPcCollapsed = true,
            TagsCollapsed = true,
            LastPath = @"C:\Last",
            ShortcutOverrides = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                ["search.focus"] = ["Ctrl+K", "F3"],
                ["tabs.close"] = [],
            },
            CommandSurface = new CommandSurfaceLayout
            {
                ToolbarDisplayMode = ToolbarActionCatalog.IconAndLabelDisplayMode,
                PrimaryToolbar =
                [
                    CommandSurfaceItem.Command(ToolbarOverflowPlanner.Settings),
                    CommandSurfaceItem.Separator(),
                    CommandSurfaceItem.Command("copy"),
                ],
            },
        };
        var bookmarks = new List<BookmarkItem>
        {
            new() { Name = "Work", Path = @"D:\Work" },
        };
        var recentPaths = new List<string>
        {
            @"D:\Work",
            @"C:\Last",
        };
        settings.FolderViewSettings.Upsert(
            FolderViewScope.Descendants,
            @"D:\Work",
            [],
            new FolderViewOptions
            {
                View = "content",
                IconSize = 48,
                SortBy = "date",
                SortAscending = false,
                ShowHidden = true,
                WorkspaceProfileId = WorkspaceProfileTemplates.DeveloperId,
            });

        var secondaryColumns = new ColumnLayout();
        secondaryColumns.ApplyPreset("developer");
        secondaryColumns.Resize("name", 321);
        await WorkspaceSettingsStore.SaveAsync(
            fileOps,
            settings,
            columns,
            secondaryColumns,
            showHidden: true,
            bookmarks,
            recentPaths,
            CancellationToken.None);
        var state = await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None);

        Assert.True(state.Settings.ShowHidden);
        Assert.Equal("light", state.Settings.Theme);
        Assert.Equal("tiles", state.Settings.DefaultView);
        Assert.Equal(96, state.Settings.DefaultIconSize);
        Assert.False(state.Settings.ConfirmDelete);
        Assert.False(state.Settings.KeepFoldersOnTop);
        Assert.Equal("custom", state.Settings.StartLocation);
        Assert.Equal(@"D:\Work", state.Settings.CustomPath);
        Assert.True(state.Settings.OpenInNewTab);
        Assert.True(state.Settings.ProgressQueueVisible);
        Assert.True(state.Settings.ShowFolderSizes);
        Assert.False(state.Settings.PreviewVisible);
        Assert.True(state.Settings.PreviewPinned);
        Assert.False(state.Settings.PreviewAutoCollapse);
        Assert.True(state.Settings.PreviewRenderHtml);
        Assert.True(state.Settings.PreviewVideoPlaybackEnabled);
        Assert.False(state.Settings.VideoThumbnailsUseGpu);
        Assert.True(state.Settings.ReadOnlineOnlyFiles);
        Assert.Equal(UiSettings.PreviewMaxWidth, state.Settings.PreviewWidth);
        Assert.Equal(UiSettings.DualPaneMinPercent, state.Settings.DualPanePrimaryPercent);
        Assert.Equal(UiSettings.FilePaneMinWidth, state.Settings.DualPanePrimaryWidth);
        Assert.Equal("developer", state.Settings.ColumnPreset);
        Assert.Equal("developer", state.Settings.SecondaryColumnPreset);
        Assert.Equal(321, state.Settings.ColumnWidths["name"]);
        Assert.Equal(321, state.Settings.SecondaryColumnWidths["name"]);
        Assert.Contains("primary", ipc.Settings["columnWidths"]);
        Assert.Contains("secondary", ipc.Settings["columnWidths"]);
        Assert.False(state.Settings.ShowQuickAccess);
        Assert.True(state.Settings.ShowFolderTree);
        Assert.False(state.Settings.ShowBookmarks);
        Assert.False(state.Settings.ShowRecentLocations);
        Assert.False(state.Settings.ShowSmartFolders);
        Assert.False(state.Settings.ShowTags);
        Assert.False(state.Settings.SidebarVisible);
        Assert.Equal(UiSettings.SidebarMaxWidth, state.Settings.SidebarWidth);
        Assert.True(state.Settings.QuickAccessCollapsed);
        Assert.True(state.Settings.MyPcCollapsed);
        Assert.True(state.Settings.TagsCollapsed);
        Assert.Equal(@"C:\Last", state.Settings.LastPath);
        Assert.Equal(["Ctrl+K", "F3"], state.Settings.ShortcutOverrides["search.focus"]);
        Assert.Equal([], state.Settings.ShortcutOverrides["tabs.close"]);
        Assert.Equal(ToolbarActionCatalog.IconAndLabelDisplayMode, state.Settings.CommandSurface.ToolbarDisplayMode);
        Assert.Equal([ToolbarOverflowPlanner.Settings, "copy"], state.Settings.CommandSurface.VisiblePrimaryActionIds());
        var folderRule = Assert.Single(state.Settings.FolderViewSettings.Rules);
        Assert.Equal(FolderViewRuleScope.Descendants, folderRule.Scope);
        Assert.Equal("content", folderRule.Options.View);
        Assert.False(folderRule.Options.SortAscending);
        Assert.True(folderRule.Options.ShowHidden);
        Assert.Equal(WorkspaceProfileTemplates.DeveloperId, folderRule.Options.WorkspaceProfileId);
        Assert.Equal("true", ipc.Settings["progressQueue.visible"]);
        Assert.Equal("true", ipc.Settings["preview.renderHtml"]);
        Assert.Equal("true", ipc.Settings["preview.videoPlayback"]);
        // The file service reads this key itself, for every video thumbnail it makes.
        Assert.Equal("false", ipc.Settings["videoThumbnailsUseGpu"]);
        Assert.Equal("true", ipc.Settings["readOnlineOnlyFiles"]);
        Assert.Equal("light", ipc.Settings["theme"]);
        Assert.Equal(1, ipc.GetDbSettingsCalls);
        Assert.Equal(0, ipc.GetDbSettingCalls);
        Assert.Contains("theme", ipc.LastGetDbSettingsKeys);
        Assert.Contains("previewVisible", ipc.LastGetDbSettingsKeys);
        Assert.Contains("places.bookmarks", ipc.LastGetDbSettingsKeys);
        Assert.Contains("\"search.focus\"", ipc.Settings[KeyboardShortcutMap.SettingsKey], StringComparison.Ordinal);
        Assert.Contains("\"copy\"", ipc.Settings[CommandSurfaceLayout.SettingsKey], StringComparison.Ordinal);
        Assert.Contains("\"scope\": \"descendants\"", ipc.Settings[FolderViewSettingsDocument.SettingsKey], StringComparison.Ordinal);
        Assert.DoesNotContain("\"previewVisible\"", ipc.Settings[FolderViewSettingsDocument.SettingsKey], StringComparison.Ordinal);
        Assert.Equal(bookmarks.Single().Path, state.Bookmarks.Single().Path);
        Assert.Equal(recentPaths, state.RecentPaths);
    }

    /// <summary>A profile saved before the switch existed has no value for it: the graphics card stays on.</summary>
    [Fact]
    public async Task LoadAsync_WithoutTheVideoSwitchLeavesTheGraphicsCardOn()
    {
        var fileOps = new FileOperationService(new ConfigurableIpc());

        var state = await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None);

        Assert.True(state.Settings.VideoThumbnailsUseGpu);
    }

    [Fact]
    public async Task LoadAsync_SanitizesPlacesAndIgnoresMalformedColumnWidths()
    {
        var ipc = new ConfigurableIpc();
        var fileOps = new FileOperationService(ipc);
        ipc.Settings["columnWidths"] = "{not json";
        ipc.Settings[KeyboardShortcutMap.SettingsKey] = """
            {
              "search.focus": "Ctrl+K",
              "tabs.close": [],
              "directory.refresh": [ "F5" ],
              "tabs.jump": [ "Ctrl+9" ]
            }
            """;
        ipc.Settings["places.bookmarks"] = JsonSerializer.Serialize(new[]
        {
            new BookmarkItem { Name = "", Path = "  C:\\Work  " },
            new BookmarkItem { Name = "Duplicate", Path = "c:\\work" },
            new BookmarkItem { Name = "Blank", Path = "   " },
            new BookmarkItem { Name = "Temp", Path = "D:\\Temp" },
        });
        ipc.Settings["places.recents"] = JsonSerializer.Serialize(new[]
        {
            "  C:\\Work  ",
            "c:\\work",
            "",
            "D:\\Temp",
            "E:\\More",
        });

        var state = await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None);

        Assert.Empty(state.Settings.ColumnWidths);
        Assert.Empty(state.Settings.SecondaryColumnWidths);
        Assert.Equal(["Ctrl+K"], state.Settings.ShortcutOverrides["search.focus"]);
        Assert.Equal([], state.Settings.ShortcutOverrides["tabs.close"]);
        Assert.False(state.Settings.ShortcutOverrides.ContainsKey("directory.refresh"));
        Assert.False(state.Settings.ShortcutOverrides.ContainsKey("tabs.jump"));
        Assert.Equal(
            [
                @"C:\Work",
                @"D:\Temp",
            ],
            state.Bookmarks.Select(bookmark => bookmark.Path));
        Assert.Equal("Work", state.Bookmarks[0].Name);
        Assert.Equal(
            [
                @"C:\Work",
                @"D:\Temp",
                @"E:\More",
            ],
            state.RecentPaths);
    }

    [Fact]
    public async Task LoadAsync_MigratesFlatColumnWidthsToBothPanes()
    {
        var ipc = new ConfigurableIpc();
        ipc.Settings["columnPreset"] = "details";
        ipc.Settings["columnWidths"] = """{"name": 333, "size": 111}""";
        var fileOps = new FileOperationService(ipc);

        var state = await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None);

        Assert.Equal("details", state.Settings.ColumnPreset);
        Assert.Equal("details", state.Settings.SecondaryColumnPreset);
        Assert.Equal(333, state.Settings.ColumnWidths["name"]);
        Assert.Equal(111, state.Settings.ColumnWidths["size"]);
        Assert.Equal(333, state.Settings.SecondaryColumnWidths["name"]);
        Assert.Equal(111, state.Settings.SecondaryColumnWidths["size"]);
    }

    [Fact]
    public async Task SaveAndLoadAsync_KeepsIndependentPaneColumnWidths()
    {
        var ipc = new ConfigurableIpc();
        var fileOps = new FileOperationService(ipc);
        var primary = new ColumnLayout();
        primary.Resize("name", 280);
        var secondary = new ColumnLayout();
        secondary.ApplyPreset("developer");
        secondary.Resize("name", 410);
        var settings = UiSettings.CreateDefault();
        settings.ColumnPreset = "default";
        settings.SecondaryColumnPreset = "developer";

        await WorkspaceSettingsStore.SaveAsync(
            fileOps,
            settings,
            primary,
            secondary,
            showHidden: false,
            bookmarks: [],
            recentPaths: [],
            CancellationToken.None);
        var state = await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None);

        Assert.Equal("default", state.Settings.ColumnPreset);
        Assert.Equal("developer", state.Settings.SecondaryColumnPreset);
        Assert.Equal(280, state.Settings.ColumnWidths["name"]);
        Assert.Equal(410, state.Settings.SecondaryColumnWidths["name"]);
    }

    [Fact]
    public async Task PluginSectionCollapse_RoundTripsThroughWorkspaceSettings()
    {
        var ipc = new ConfigurableIpc();
        var fileOps = new FileOperationService(ipc);
        var settings = UiSettings.CreateDefault();
        Assert.Empty(settings.CollapsedPluginSidebarSections);
        settings.CollapsedPluginSidebarSections = ["com.a.b:s", "", "com.a.b:s", "com.c.d:t"];

        await WorkspaceSettingsStore.SaveAsync(
            fileOps,
            settings,
            new ColumnLayout(),
            new ColumnLayout(),
            showHidden: false,
            bookmarks: [],
            recentPaths: [],
            CancellationToken.None);
        var state = await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None);

        Assert.Equal(["com.a.b:s", "com.c.d:t"], state.Settings.CollapsedPluginSidebarSections);
        Assert.Equal(["com.a.b:s", "com.c.d:t"], JsonSerializer.Deserialize<string[]>(ipc.Settings["sidebar.pluginSectionsCollapsed"])!);
        Assert.Contains("sidebar.pluginSectionsCollapsed", ipc.LastGetDbSettingsKeys);

        // A missing or malformed value restores an empty list.
        ipc.Settings["sidebar.pluginSectionsCollapsed"] = "{not json";
        Assert.Empty((await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None)).Settings.CollapsedPluginSidebarSections);
        ipc.Settings.Remove("sidebar.pluginSectionsCollapsed");
        Assert.Empty((await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None)).Settings.CollapsedPluginSidebarSections);
    }

    [Fact]
    public async Task PanelSizes_RoundTripAndClamp()
    {
        var ipc = new ConfigurableIpc();
        var fileOps = new FileOperationService(ipc);
        var defaults = UiSettings.CreateDefault();
        Assert.Equal(320, defaults.PluginPanelBottomHeight);
        Assert.Equal(360, defaults.PluginPanelRightWidth);

        var settings = UiSettings.CreateDefault();
        settings.PluginPanelBottomHeight = 412.5;
        settings.PluginPanelRightWidth = 444;
        await WorkspaceSettingsStore.SaveAsync(
            fileOps,
            settings,
            new ColumnLayout(),
            new ColumnLayout(),
            showHidden: false,
            bookmarks: [],
            recentPaths: [],
            CancellationToken.None);
        var state = await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None);

        Assert.Equal(412.5, state.Settings.PluginPanelBottomHeight);
        Assert.Equal(444, state.Settings.PluginPanelRightWidth);
        Assert.Equal("412.5", ipc.Settings["pluginPanel.bottomHeight"]);
        Assert.Equal("444", ipc.Settings["pluginPanel.rightWidth"]);
        Assert.Contains("pluginPanel.bottomHeight", ipc.LastGetDbSettingsKeys);
        Assert.Contains("pluginPanel.rightWidth", ipc.LastGetDbSettingsKeys);

        // Below the minimum clamps up; a value that is not a number restores the default.
        ipc.Settings["pluginPanel.bottomHeight"] = "12";
        ipc.Settings["pluginPanel.rightWidth"] = "wide";
        state = await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None);
        Assert.Equal(PluginPanelLayout.BottomMinHeight, state.Settings.PluginPanelBottomHeight);
        Assert.Equal(PluginPanelLayout.RightDefaultWidth, state.Settings.PluginPanelRightWidth);

        // A save clamps too, so a stored value is always one a later load accepts.
        settings.PluginPanelBottomHeight = double.NaN;
        settings.PluginPanelRightWidth = 1;
        await WorkspaceSettingsStore.SaveAsync(
            fileOps,
            settings,
            new ColumnLayout(),
            new ColumnLayout(),
            showHidden: false,
            bookmarks: [],
            recentPaths: [],
            CancellationToken.None);
        Assert.Equal(PluginPanelLayout.BottomDefaultHeight, settings.PluginPanelBottomHeight);
        Assert.Equal(PluginPanelLayout.RightMinWidth, settings.PluginPanelRightWidth);
        Assert.Equal("320", ipc.Settings["pluginPanel.bottomHeight"]);
        Assert.Equal("260", ipc.Settings["pluginPanel.rightWidth"]);

        ipc.Settings.Remove("pluginPanel.bottomHeight");
        ipc.Settings.Remove("pluginPanel.rightWidth");
        state = await WorkspaceSettingsStore.LoadAsync(fileOps, CancellationToken.None);
        Assert.Equal(PluginPanelLayout.BottomDefaultHeight, state.Settings.PluginPanelBottomHeight);
        Assert.Equal(PluginPanelLayout.RightDefaultWidth, state.Settings.PluginPanelRightWidth);
    }

    /// <summary>
    /// A settings store that records every write and runs <see cref="DuringFirstWrite"/> inside the first one, as a
    /// UI-thread change racing a save on the thread pool would.
    /// </summary>
    private sealed class RacingSettingsBackend : ISettingsBackend
    {
        public Dictionary<string, string> Written { get; } = new(StringComparer.Ordinal);

        public Action? DuringFirstWrite { get; set; }

        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(Written.TryGetValue(key, out var value) ? value : null);

        public Task<IReadOnlyDictionary<string, string?>> GetSettingsAsync(IReadOnlyList<string> keys, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string?>>(keys.ToDictionary(
                key => key,
                key => Written.TryGetValue(key, out var value) ? value : null,
                StringComparer.Ordinal));

        public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
        {
            // Every write completes asynchronously, as a real IPC call does.
            await Task.Yield();
            if (DuringFirstWrite is { } change)
            {
                DuringFirstWrite = null;
                change();
            }

            Written[key] = value;
        }
    }

    /// <summary>A settings store that records every key read and written.</summary>
    private sealed class RecordingSettingsBackend : ISettingsBackend
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public List<string> ReadKeys { get; } = [];

        public List<string> WrittenKeys { get; } = [];

        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
        {
            ReadKeys.Add(key);
            return Task.FromResult(Values.TryGetValue(key, out var value) ? value : null);
        }

        public Task<IReadOnlyDictionary<string, string?>> GetSettingsAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
        {
            ReadKeys.AddRange(keys);
            return Task.FromResult<IReadOnlyDictionary<string, string?>>(keys.ToDictionary(
                key => key,
                key => Values.TryGetValue(key, out var value) ? value : null,
                StringComparer.Ordinal));
        }

        public Task SetSettingAsync(string key, string value, CancellationToken ct = default)
        {
            WrittenKeys.Add(key);
            Values[key] = value;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task SaveAsync_NoLongerWritesEnableGitIntegration()
    {
        // The Git plugin's "enabled" setting migrates from this key (settings[].migrateFrom), so
        // core must leave the user's last stored value alone: never read it, never write it.
        var backend = new RecordingSettingsBackend();
        backend.Values["enableGitIntegration"] = "false";

        await WorkspaceSettingsStore.SaveAsync(
            backend,
            UiSettings.CreateDefault(),
            new ColumnLayout(),
            new ColumnLayout(),
            showHidden: false,
            bookmarks: [],
            recentPaths: [],
            CancellationToken.None);
        await WorkspaceSettingsStore.LoadAsync(backend, CancellationToken.None);

        Assert.NotEmpty(backend.WrittenKeys);
        Assert.NotEmpty(backend.ReadKeys);
        Assert.DoesNotContain("enableGitIntegration", backend.WrittenKeys, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("enableGitIntegration", backend.ReadKeys, StringComparer.OrdinalIgnoreCase);
        Assert.Equal("false", backend.Values["enableGitIntegration"]);
    }

    [Fact]
    public async Task SaveAsync_ListsChangedDuringTheSave_SaveTheCallTimeValuesAndKeepTheChange()
    {
        var settings = UiSettings.CreateDefault();
        settings.CollapsedPluginSidebarSections = ["com.a.b:s"];
        var callTimeLayout = settings.CommandSurface.ToJson();
        var backend = new RacingSettingsBackend
        {
            DuringFirstWrite = () =>
            {
                // A section toggle (copy-on-write) and a plugin's toolbar offer land while the save runs.
                settings.CollapsedPluginSidebarSections = [.. settings.CollapsedPluginSidebarSections, "com.c.d:t"];
                settings.CommandSurface.EnsurePrimaryItem("plugin:a:b");
            },
        };

        await WorkspaceSettingsStore.SaveAsync(
            backend,
            settings,
            new ColumnLayout(),
            new ColumnLayout(),
            showHidden: false,
            bookmarks: [],
            recentPaths: [],
            CancellationToken.None);

        Assert.Equal(["com.a.b:s"], JsonSerializer.Deserialize<string[]>(backend.Written["sidebar.pluginSectionsCollapsed"])!);
        Assert.Equal(callTimeLayout, backend.Written[CommandSurfaceLayout.SettingsKey]);
        Assert.Equal(["com.a.b:s", "com.c.d:t"], settings.CollapsedPluginSidebarSections);
        Assert.Contains("plugin:a:b", settings.CommandSurface.OfferedPrimaryItems);
    }
}
