using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The file all of SumaFile's settings are exported to and imported from, the copy kept before an import, and
/// putting one page of Settings back to its defaults.
/// </summary>
public class SettingsArchiveTests
{
    private sealed class Store : ISettingsBackend
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public List<string> Written { get; } = [];

        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(Values.TryGetValue(key, out var value) ? value : null);

        public Task<IReadOnlyDictionary<string, string?>> GetSettingsAsync(IReadOnlyList<string> keys, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string?>>(keys.ToDictionary(
                key => key,
                key => Values.TryGetValue(key, out var value) ? value : null,
                StringComparer.Ordinal));

        public Task SetSettingAsync(string key, string value, CancellationToken ct = default)
        {
            Written.Add(key);
            Values[key] = value;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task SelectionPresetsRoundTripWithoutPersonalListsAndAnImportCanBeUndone()
    {
        var store = new Store();
        var library = new SelectionPresets(store);
        var first = new SelectionPreset(Guid.NewGuid(), "Pending", new("*.txt", When: "rating == 0"));
        await library.SaveAsync(null, first);
        store.Values[DestinationLists.SettingKey] = "private destination";
        var archive = await SettingsArchive.ExportAsync(store, "3.0.0", When);
        Assert.DoesNotContain("private destination", archive);
        Assert.Equal(first, Assert.Single(SelectionPresets.Parse(SettingsArchive.Read(archive).Accepted[SelectionPresets.SettingKey])));
        var changed = first with { Name = "Review" };
        await library.SaveAsync(first, changed);
        var applied = await SettingsArchive.ImportAsync(store, archive, "3.0.0", When);
        Assert.Equal(1, applied.Applied);
        Assert.Equal(first, Assert.Single(await library.LoadAsync()));
        Assert.True(await SettingsArchive.UndoImportAsync(store));
        Assert.Equal(changed, Assert.Single(await library.LoadAsync()));
        var malformed = Archive((SelectionPresets.SettingKey, "[{}]"), ("theme", "dark"));
        var skipped = await SettingsArchive.ImportAsync(store, malformed, "3.0.0", When);
        Assert.Equal(SelectionPresets.SettingKey, Assert.Single(skipped.Skipped).Key);
        Assert.Equal(changed, Assert.Single(await library.LoadAsync()));
    }

    private static readonly DateTimeOffset When = new(2026, 12, 9, 10, 30, 0, TimeSpan.Zero);

    /// <summary>A settings file with exactly these entries, whether SumaFile would write them or not.</summary>
    private static string Archive(params (string Key, string Value)[] settings) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["format"] = SettingsArchive.Format,
            ["version"] = SettingsArchive.Version,
            ["settings"] = settings.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
        });

    [Fact]
    public async Task AnExportHoldsTheSettingsThatAreSetAndNothingElse()
    {
        var store = new Store();
        store.Values["theme"] = "dark";
        store.Values["confirmDelete"] = "false";
        store.Values["transfer.policy"] = """{"mode":"conservative"}""";
        store.Values["plugin.com.example.remote.accounts"] = """{"password":"hunter2"}""";
        store.Values["places.recents"] = """["C:\\Private"]""";
        store.Values["lastPath"] = @"C:\Private";

        var json = await SettingsArchive.ExportAsync(store, "1.2.0", When);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal("sumafile-settings", root.GetProperty("format").GetString());
        Assert.Equal(SettingsArchive.Version, root.GetProperty("version").GetInt32());
        Assert.Equal("1.2.0", root.GetProperty("app").GetString());
        var settings = root.GetProperty("settings");
        Assert.Equal("dark", settings.GetProperty("theme").GetString());
        Assert.Equal("false", settings.GetProperty("confirmDelete").GetString());
        Assert.Equal("""{"mode":"conservative"}""", settings.GetProperty("transfer.policy").GetString());
        Assert.Equal(3, settings.EnumerateObject().Count());
        Assert.DoesNotContain("hunter2", json);
        Assert.DoesNotContain("Private", json);
    }

    [Fact]
    public void NoKeyOfAPluginOrOfTheSessionCanBeExported()
    {
        Assert.DoesNotContain(SettingsArchive.Keys, key => key.StartsWith("plugin.", StringComparison.Ordinal));
        Assert.DoesNotContain("lastPath", SettingsArchive.Keys);
        Assert.DoesNotContain("places.recents", SettingsArchive.Keys);
        Assert.DoesNotContain("workspace-layout", SettingsArchive.Keys);
        Assert.DoesNotContain("transfer.learning.v1", SettingsArchive.Keys);
        Assert.DoesNotContain("transfer.overrides.v1", SettingsArchive.Keys);
        Assert.DoesNotContain(SettingsArchive.BackupKey, SettingsArchive.Keys);
    }

    [Fact]
    public void EveryKeyTheAppLoadsIsEitherExportedOrLeftOutOnPurpose()
    {
        var known = SettingsArchive.Keys.Concat(SettingsArchive.LeftOut).ToHashSet(StringComparer.Ordinal);
        var missing = WorkspaceSettingsStore.LoadedKeys.Where(key => !known.Contains(key)).ToList();
        Assert.True(missing.Count == 0, "Neither exported nor left out on purpose: " + string.Join(", ", missing));
        Assert.Empty(SettingsArchive.Keys.Intersect(SettingsArchive.LeftOut));
        Assert.Equal(SettingsArchive.Keys.Count, SettingsArchive.Keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void WhatWasWrittenIsReadBack()
    {
        var read = SettingsArchive.Read(Archive(("theme", "light"), ("defaultIconSize", "48"), ("sidebar.showTags", "false")));

        Assert.Null(read.Error);
        Assert.Equal("light", read.Accepted["theme"]);
        Assert.Equal("48", read.Accepted["defaultIconSize"]);
        Assert.Equal("false", read.Accepted["sidebar.showTags"]);
        Assert.Empty(read.Skipped);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"format":"something-else","version":1,"settings":{}}""")]
    [InlineData("""{"format":"sumafile-settings","version":1}""")]
    [InlineData("""{"format":"sumafile-settings","version":"1","settings":{}}""")]
    [InlineData("""{"format":"sumafile-settings","version":0,"settings":{}}""")]
    [InlineData("""{"format":"sumafile-settings","version":1,"settings":[]}""")]
    public void AFileThatIsNotASettingsFileIsRefusedWhole(string json)
    {
        var read = SettingsArchive.Read(json);

        Assert.NotNull(read.Error);
        Assert.Empty(read.Accepted);
    }

    [Fact]
    public void AFileFromANewerVersionIsRefusedAndSaysSo()
    {
        var read = SettingsArchive.Read(
            """{"format":"sumafile-settings","version":""" + (SettingsArchive.Version + 1)
            + ""","settings":{"theme":"dark"}}""");

        Assert.Contains("newer", read.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(read.Accepted);
    }

    [Fact]
    public void AFileThatIsTooLargeIsRefusedBeforeItIsRead()
    {
        var read = SettingsArchive.Read(new string('[', SettingsArchive.MaxLength + 1));

        Assert.Contains("too large", read.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("confirmDelete", "yes")]
    [InlineData("confirmDelete", "")]
    [InlineData("theme", "purple")]
    [InlineData("defaultView", "gallery")]
    [InlineData("defaultIconSize", "big")]
    [InlineData("defaultIconSize", "100000")]
    [InlineData("sidebar.width", "NaN")]
    [InlineData("sidebar.width", "-4")]
    [InlineData("thumbnailCacheMaxMb", "-1")]
    [InlineData("transfer.policy", "{not json")]
    [InlineData("transfer.policy", "[1,2]")]
    [InlineData("transfer.policy", """{"mountedCloudFolders":"relative"}""")]
    [InlineData("transfer.policy", """{"mountedCloudFolders":null}""")]
    [InlineData("transfer.policy", """{"mountedCloudFolders":"\"X:\\Cloud\""}""")]
    [InlineData("shortcutOverrides", "\"text\"")]
    [InlineData("places.bookmarks", "{}")]
    [InlineData("customPath", "C:\\a\0b")]
    [InlineData("diagnostics.logLevel", "everything")]
    [InlineData("fileList.sizeFormat", "roman")]
    public void AValueOfTheWrongKindIsSkippedAndNamed(string key, string value)
    {
        var read = SettingsArchive.Read(Archive((key, value), ("showHidden", "true")));

        Assert.Null(read.Error);
        Assert.Equal("true", read.Accepted["showHidden"]);
        Assert.False(read.Accepted.ContainsKey(key));
        Assert.Contains(read.Skipped, skipped => skipped.Key == key && skipped.Reason.Length > 0);
    }

    [Fact]
    public void AKeyThatIsNotASettingOfSumaFileIsNeverAccepted()
    {
        var read = SettingsArchive.Read(Archive(
            ("plugin.com.example.remote.accounts", "{}"),
            ("lastPath", @"C:\Somewhere"),
            ("settings.backup.beforeImport", "{}"),
            ("made.up", "1"),
            ("theme", "dark")));

        Assert.Equal(["theme"], read.Accepted.Keys);
        Assert.Equal(4, read.Unknown);
    }

    [Fact]
    public void AValueThatIsNotTextIsSkipped()
    {
        var read = SettingsArchive.Read(
            """{"format":"sumafile-settings","version":1,"settings":{"confirmDelete":false,"theme":"dark","defaultIconSize":48}}""");

        Assert.Equal(["theme"], read.Accepted.Keys);
        Assert.Equal(2, read.Skipped.Count);
    }

    [Fact]
    public async Task AnImportWritesWhatIsAcceptedAndKeepsWhatWasThereBefore()
    {
        var store = new Store();
        store.Values["theme"] = "dark";
        store.Values["showHidden"] = "true";
        store.Values["lastPath"] = @"C:\Here";

        var result = await SettingsArchive.ImportAsync(
            store,
            Archive(("theme", "light"), ("confirmDelete", "false"), ("defaultView", "gallery")),
            "1.2.0",
            When);

        Assert.Null(result.Error);
        Assert.Equal(2, result.Applied);
        Assert.Single(result.Skipped);
        Assert.Equal("light", store.Values["theme"]);
        Assert.Equal("false", store.Values["confirmDelete"]);
        Assert.Equal("true", store.Values["showHidden"]);
        Assert.Equal(@"C:\Here", store.Values["lastPath"]);
        Assert.False(store.Values.ContainsKey("defaultView"));

        var before = SettingsArchive.Read(store.Values[SettingsArchive.BackupKey]);
        Assert.Equal("dark", before.Accepted["theme"]);
        Assert.Equal("true", before.Accepted["showHidden"]);
        Assert.False(before.Accepted.ContainsKey("confirmDelete"));
    }

    [Fact]
    public async Task TheCopyFromBeforeIsWrittenBeforeAnySetting()
    {
        var store = new Store();
        store.Values["theme"] = "dark";

        await SettingsArchive.ImportAsync(store, Archive(("theme", "light")), "1.2.0", When);

        Assert.Equal(SettingsArchive.BackupKey, store.Written[0]);
    }

    [Fact]
    public async Task AFileThatIsRefusedChangesNothingAndKeepsTheEarlierCopy()
    {
        var store = new Store();
        store.Values["theme"] = "dark";
        store.Values[SettingsArchive.BackupKey] = "earlier";

        var result = await SettingsArchive.ImportAsync(store, "not json", "1.2.0", When);

        Assert.NotNull(result.Error);
        Assert.Equal(0, result.Applied);
        Assert.Empty(store.Written);
        Assert.Equal("earlier", store.Values[SettingsArchive.BackupKey]);
    }

    [Fact]
    public async Task AFileWithNothingToApplyKeepsTheEarlierCopy()
    {
        var store = new Store();
        store.Values[SettingsArchive.BackupKey] = "earlier";

        var result = await SettingsArchive.ImportAsync(store, Archive(("theme", "purple")), "1.2.0", When);

        Assert.Null(result.Error);
        Assert.Equal(0, result.Applied);
        Assert.Empty(store.Written);
    }

    [Fact]
    public async Task UndoingAnImportPutsBackWhatWasThereAndClearsWhatWasNot()
    {
        var store = new Store();
        store.Values["theme"] = "dark";
        await SettingsArchive.ImportAsync(
            store, Archive(("theme", "light"), ("confirmDelete", "false")), "1.2.0", When);

        Assert.True(await SettingsArchive.CanUndoImportAsync(store));
        var undone = await SettingsArchive.UndoImportAsync(store);

        Assert.True(undone);
        Assert.Equal("dark", store.Values["theme"]);
        // A key that was not set before is set to nothing, which every reader takes as its default.
        Assert.Equal("", store.Values["confirmDelete"]);
        Assert.False(await SettingsArchive.CanUndoImportAsync(store));
        Assert.False(await SettingsArchive.UndoImportAsync(store));
    }

    [Fact]
    public async Task UndoingWithADamagedCopyChangesNothing()
    {
        var store = new Store();
        store.Values["theme"] = "light";
        store.Values[SettingsArchive.BackupKey] = "{damaged";

        Assert.False(await SettingsArchive.CanUndoImportAsync(store));
        Assert.False(await SettingsArchive.UndoImportAsync(store));
        Assert.Equal("light", store.Values["theme"]);
    }

    /// <summary>A store whose writes fail from the nth one on, as a file service that goes away does.</summary>
    private sealed class FailingStore(int failFrom, int failures = int.MaxValue) : ISettingsBackend
    {
        private int _writes;
        private int _failed;

        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(Values.TryGetValue(key, out var value) ? value : null);

        public Task<IReadOnlyDictionary<string, string?>> GetSettingsAsync(IReadOnlyList<string> keys, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string?>>(keys.ToDictionary(
                key => key,
                key => Values.TryGetValue(key, out var value) ? value : null,
                StringComparer.Ordinal));

        public Task SetSettingAsync(string key, string value, CancellationToken ct = default)
        {
            if (++_writes >= failFrom && _failed < failures)
            {
                _failed++;
                throw new IOException("the file service went away");
            }

            Values[key] = value;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// F26 of the audit of 2026-12-09. An import writes its settings one by one. When a write failed part-way,
    /// the settings written before it stayed: a mix of the file's and the user's, which nothing showed.
    /// </summary>
    [Fact]
    public async Task AnImportThatFailsPartWayPutsBackWhatItHadWritten()
    {
        // The writes: the copy from before, the mark that an import is under way, then the settings in the order
        // of their keys. The third setting fails, once; putting the first two back works.
        var store = new FailingStore(failFrom: 5, failures: 1);
        store.Values["confirmDelete"] = "true";
        store.Values["theme"] = "dark";

        await Assert.ThrowsAsync<IOException>(() => SettingsArchive.ImportAsync(
            store,
            Archive(("confirmDelete", "false"), ("defaultView", "list"), ("showHidden", "true"), ("theme", "light")),
            "1.2.0",
            When));

        Assert.Equal("true", store.Values["confirmDelete"]);
        Assert.Equal("dark", store.Values["theme"]);
        // A setting that had no value before is set to nothing, which its reader takes as its default.
        Assert.Equal("", store.Values["defaultView"]);
        // The one whose write failed is put back as well: a write that reports a failure may have been made.
        Assert.Equal("", store.Values.GetValueOrDefault("showHidden", ""));
        Assert.Equal("", store.Values[SettingsArchive.UnfinishedKey]);
    }

    /// <summary>
    /// When what was written cannot be put back either, the settings are mixed. The copy from before then stays
    /// what it is: the next import must not take the mixed state for "before" and write it over that copy.
    /// </summary>
    [Fact]
    public async Task AfterAnImportThatCouldNotBePutBackTheCopyFromBeforeIsKept()
    {
        var store = new FailingStore(failFrom: 4);
        store.Values["confirmDelete"] = "true";
        store.Values["theme"] = "dark";

        await Assert.ThrowsAsync<IOException>(() => SettingsArchive.ImportAsync(
            store, Archive(("confirmDelete", "false"), ("theme", "light")), "1.2.0", When));

        // Mixed: one setting of the file is in, and it could not be put back.
        Assert.Equal("false", store.Values["confirmDelete"]);
        Assert.Equal("dark", store.Values["theme"]);
        var kept = store.Values[SettingsArchive.BackupKey];
        Assert.Equal("true", SettingsArchive.Read(kept).Accepted["confirmDelete"]);

        // Tried again, on a store that works: the copy from before is still the one from before the first try.
        var again = new Store();
        foreach (var (key, value) in store.Values) again.Values[key] = value;
        var result = await SettingsArchive.ImportAsync(
            again, Archive(("confirmDelete", "false"), ("theme", "light")), "1.2.0", When);

        Assert.Null(result.Error);
        Assert.Equal("light", again.Values["theme"]);
        Assert.Equal(kept, again.Values[SettingsArchive.BackupKey]);
        Assert.Equal("", again.Values[SettingsArchive.UnfinishedKey]);
        Assert.True(await SettingsArchive.UndoImportAsync(again));
        Assert.Equal("true", again.Values["confirmDelete"]);
        Assert.Equal("dark", again.Values["theme"]);
    }

    /// <summary>
    /// F66 of the audit of 2026-12-09. A number was accepted when it could be read as a number at all, with a
    /// decimal point, an exponent or spaces. The settings that hold a whole number are read as one, by the app and
    /// by the file service: such a value was counted as imported and then read as the default, or as two
    /// different numbers.
    /// </summary>
    [Theory]
    [InlineData("thumbnailCacheMaxMb", "50", true)]
    [InlineData("thumbnailCacheMaxMb", "0", true)]
    [InlineData("thumbnailCacheMaxMb", "4294967295", true)]
    [InlineData("thumbnailCacheMaxMb", "4294967296", false)]
    [InlineData("thumbnailCacheMaxMb", " 50", false)]
    [InlineData("thumbnailCacheMaxMb", "50 ", false)]
    [InlineData("thumbnailCacheMaxMb", "50.0", false)]
    [InlineData("thumbnailCacheMaxMb", "5e1", false)]
    [InlineData("thumbnailCacheMaxMb", "+50", false)]
    [InlineData("thumbnailCacheMaxMb", "", false)]
    [InlineData("defaultIconSize", "48", true)]
    [InlineData("defaultIconSize", "48.0", false)]
    [InlineData("defaultIconSize", "4.8e1", false)]
    [InlineData("sidebar.width", "232.5", true)]
    [InlineData("sidebar.width", "2.325e2", true)]
    [InlineData("sidebar.width", " 232", false)]
    public void ANumberIsTakenOnlyAsItsReadersCanReadIt(string key, string value, bool taken)
    {
        var read = SettingsArchive.Read(Archive((key, value)));

        Assert.Equal(taken, read.Accepted.ContainsKey(key));
        Assert.Equal(taken, read.Skipped.Count == 0);
    }

    [Fact]
    public async Task WhatIsExportedCanBeImportedAgainWhole()
    {
        var source = new Store();
        var settings = UiSettings.CreateDefault();
        settings.Theme = "dark";
        settings.SidebarWidth = 300;
        settings.ShortcutOverrides["file.rename"] = ["F2", "Ctrl+R"];
        settings.SingleClickOpen = true;
        settings.SizeFormat = "decimal";
        await WorkspaceSettingsStore.SaveAsync(
            source, settings, new ColumnLayout(), new ColumnLayout(), showHidden: true,
            [new BookmarkItem { Name = "Work", Path = @"C:\Work" }], [@"C:\Recent"], CancellationToken.None);
        await TransferPolicyStore.SaveAsync(source, new TransferPolicy { Mode = "manual", ManualConcurrency = 3 });

        var target = new Store();
        var result = await SettingsArchive.ImportAsync(
            target, await SettingsArchive.ExportAsync(source, "1.2.0", When), "1.2.0", When);

        Assert.Null(result.Error);
        Assert.Empty(result.Skipped);
        var loaded = await WorkspaceSettingsStore.LoadAsync(target, CancellationToken.None);
        Assert.Equal("dark", loaded.Settings.Theme);
        Assert.Equal(300, loaded.Settings.SidebarWidth);
        Assert.True(loaded.Settings.ShowHidden);
        Assert.True(loaded.Settings.SingleClickOpen);
        Assert.Equal("decimal", loaded.Settings.SizeFormat);
        Assert.Equal(["F2", "Ctrl+R"], loaded.Settings.ShortcutOverrides["file.rename"]);
        Assert.Equal(@"C:\Work", Assert.Single(loaded.Bookmarks).Path);
        Assert.Empty(loaded.RecentPaths);
        Assert.Equal(3, (await TransferPolicyStore.LoadAsync(target)).ManualConcurrency);
    }

    [Fact]
    public async Task AnImportIntoARunningWorkspaceChangesItsSettingsAndIsNotUndoneByTheNextSave()
    {
        var ipc = new ConfigurableIpc();
        var fileOps = new FileOperationService(ipc);
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), fileOps);
        await workspace.InitializeAsync();
        workspace.AddBookmark(@"C:\Users\test\Desktop");
        await workspace.SaveUiSettingsAsync();
        Assert.Equal("system", workspace.Settings.Theme);

        var result = await workspace.ImportSettingsAsync(
            Archive(
                ("theme", "dark"),
                ("showHidden", "true"),
                ("fileList.sizeFormat", "decimal"),
                ("places.bookmarks", """[{"Name":"Work","Path":"C:\\Work"}]""")),
            "1.2.0");

        Assert.Null(result.Error);
        Assert.Equal(4, result.Applied);
        Assert.Equal("dark", workspace.Settings.Theme);
        Assert.True(workspace.ShowHiddenFiles);
        Assert.Equal("decimal", workspace.Settings.SizeFormat);
        Assert.Equal(@"C:\Work", Assert.Single(workspace.Bookmarks).Path);

        await workspace.SaveUiSettingsAsync();
        Assert.Equal("dark", ipc.Settings["theme"]);
        Assert.Equal("true", ipc.Settings["showHidden"]);

        Assert.True(await workspace.UndoSettingsImportAsync());
        Assert.Equal("system", workspace.Settings.Theme);
        Assert.False(workspace.ShowHiddenFiles);
        Assert.Equal(@"C:\Users\test\Desktop", Assert.Single(workspace.Bookmarks).Path);
        Assert.False(await workspace.UndoSettingsImportAsync());
    }

    [Fact]
    public async Task AnExportFromARunningWorkspaceHoldsWhatIsOnScreenNow()
    {
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        workspace.Settings.SidebarWidth = 311;

        var read = SettingsArchive.Read(await workspace.ExportSettingsAsync("1.2.0"));

        Assert.Null(read.Error);
        Assert.Equal("311", read.Accepted["sidebar.width"]);
    }

    /// <summary>A source of numbers that is the same for the same seed.</summary>
    private sealed class Seeded(ulong seed)
    {
        private ulong _state = unchecked(seed * 0x9e3779b97f4a7c15UL) ^ 0xd1b54a32d192ed03UL;

        public ulong Next()
        {
            unchecked
            {
                _state += 0x9e3779b97f4a7c15UL;
                var mixed = _state;
                mixed = (mixed ^ (mixed >> 30)) * 0xbf58476d1ce4e5b9UL;
                mixed = (mixed ^ (mixed >> 27)) * 0x94d049bb133111ebUL;
                return mixed ^ (mixed >> 31);
            }
        }

        public int Below(int end) => end <= 0 ? 0 : (int)(Next() % (ulong)end);

        public T Pick<T>(IReadOnlyList<T> from) => from[Below(from.Count)];
    }

    private static readonly string[] MadeUpValues =
    [
        "true", "false", "TRUE", "", " ", "0", "1", "-1", "48", "1e309", "NaN", "Infinity", "dark", "system", "details",
        "{}", "[]", "null", "{\"a\":", "[[[[[[[[[[[[", "\"text\"", "{\"mode\":\"manual\"}", "[\"a\",\"b\"]", "C:\\Folder",
        "\0", "\u202e", "a\nb", new string('x', 70_000), "decimal", "iso", "debug", "warn",
    ];

    /// <summary>
    /// A settings file is whatever the user picked. Whatever it holds, reading it does not throw, accepts only keys
    /// SumaFile exports, and accepts a value only when reading it again accepts it too.
    /// </summary>
    [Fact]
    public void AMadeUpSettingsFileIsReadWithoutThrowingAndAcceptsOnlyWhatItShould()
    {
        var times = BoundaryFuzzTests.Times(Environment.GetEnvironmentVariable("SUMAFILE_FUZZ_CASES"));
        var keys = SettingsArchive.Keys.Concat(["made.up", "plugin.x.y", "lastPath", ""]).ToList();
        var accepted = 0;
        for (ulong number = 0; number < 2000 * times; number++)
        {
            var random = new Seeded(number);
            var settings = new Dictionary<string, object?>(StringComparer.Ordinal);
            var count = random.Below(12);
            for (var index = 0; index < count; index++)
            {
                object? value = random.Below(8) switch
                {
                    0 => random.Below(1000),
                    1 => null,
                    2 => random.Below(2) == 0,
                    _ => random.Pick(MadeUpValues),
                };
                settings[random.Pick(keys)] = value;
            }

            var json = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["format"] = random.Below(20) == 0 ? "other" : SettingsArchive.Format,
                ["version"] = random.Below(20) == 0 ? random.Below(5) : SettingsArchive.Version,
                ["settings"] = random.Below(30) == 0 ? "none" : settings,
            });
            if (random.Below(10) == 0)
            {
                // Cut short, as a file that was not written whole.
                json = json[..random.Below(json.Length + 1)];
            }

            var read = SettingsArchive.Read(json);

            if (read.Error is not null)
            {
                Assert.True(read.Accepted.Count == 0, $"case {number}: a refused file accepted settings");
                continue;
            }

            foreach (var (key, value) in read.Accepted)
            {
                accepted++;
                Assert.True(SettingsArchive.Keys.Contains(key), $"case {number}: accepted the key {key}");
                var again = SettingsArchive.Read(SettingsArchive.Write(
                    new Dictionary<string, string?> { [key] = value }, "1.2.0", When));
                Assert.True(again.Accepted.ContainsKey(key), $"case {number}: {key} was accepted once and not again");
            }
        }

        Assert.True(accepted > 300 * (int)times, $"only {accepted} values were accepted: the cases test too little");
    }

    [Fact]
    public void APageIsPutBackToItsDefaultsAndTheOthersAreLeftAlone()
    {
        var settings = UiSettings.CreateDefault();
        settings.Theme = "dark";
        settings.DefaultIconSize = 96;
        settings.ConfirmDelete = false;
        settings.SingleClickOpen = true;
        settings.OpenInNewTab = true;
        settings.ThumbnailCacheMaxMb = 50;
        settings.ShortcutOverrides["file.rename"] = ["F3"];

        Assert.True(UiSettings.ResetPage(settings, "Behavior"));

        Assert.True(settings.ConfirmDelete);
        Assert.False(settings.SingleClickOpen);
        Assert.Equal("dark", settings.Theme);
        Assert.Equal(96, settings.DefaultIconSize);
        Assert.True(settings.OpenInNewTab);
        Assert.Equal(50u, settings.ThumbnailCacheMaxMb);
        Assert.Single(settings.ShortcutOverrides);

        Assert.True(UiSettings.ResetPage(settings, "Appearance"));
        Assert.Equal("system", settings.Theme);
        Assert.Equal(16, settings.DefaultIconSize);

        Assert.True(UiSettings.ResetPage(settings, "Shortcuts"));
        Assert.Empty(settings.ShortcutOverrides);
        Assert.True(UiSettings.ResetPage(settings, "Storage & Cache"));
        Assert.Equal(500u, settings.ThumbnailCacheMaxMb);
        Assert.True(UiSettings.ResetPage(settings, "Navigation"));
        Assert.False(settings.OpenInNewTab);
    }

    [Theory]
    [InlineData("About")]
    [InlineData("Updates")]
    [InlineData("Plugins")]
    [InlineData("")]
    [InlineData("No such page")]
    public void APageWithoutSettingsOfItsOwnHasNothingToPutBack(string page)
    {
        var settings = UiSettings.CreateDefault();
        settings.Theme = "dark";

        Assert.False(UiSettings.ResetPage(settings, page));
        Assert.Equal("dark", settings.Theme);
    }

    [Fact]
    public void EveryPageThatCanBePutBackIsNamed()
    {
        Assert.Equal(
            ["Appearance", "Navigation", "Behavior", "Storage & Cache", "Shortcuts", "Toolbar", "Context menus"],
            UiSettings.PagesWithDefaults);
    }

    [Fact]
    public void SessionCacheBudgetIsValidatedOnImport()
    {
        var key = SessionCachePolicy.Setting;
        foreach (var choice in SessionCachePolicy.Choices)
            Assert.Equal(choice, SettingsArchive.Read(Archive((key, choice))).Accepted[key]);
        Assert.Single(SettingsArchive.Read(Archive((key, "4096"))).Skipped);
    }
}
