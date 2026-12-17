using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class UiImprovementTests
{
    [Fact]
    public void Preview_PinningAndExplicitExpansionOverrideAutomaticCollapse()
    {
        var settings = new UiSettings();
        Assert.False(PreviewLayoutPolicy.ShouldCollapse(settings, false, false, 1600, false));
        Assert.False(PreviewLayoutPolicy.ShouldCollapse(settings, true, false, 1600, false));
        Assert.True(PreviewLayoutPolicy.ShouldCollapse(settings, true, true, 900, false));
        Assert.False(PreviewLayoutPolicy.ShouldCollapse(settings, true, true, 1600, false));
        Assert.False(PreviewLayoutPolicy.ShouldCollapse(settings, false, true, 900, true));
        settings.PreviewPinned = true;
        Assert.False(PreviewLayoutPolicy.ShouldCollapse(settings, false, true, 900, false));
        settings.PreviewPinned = false;
        settings.PreviewAutoCollapse = false;
        Assert.False(PreviewLayoutPolicy.ShouldCollapse(settings, false, true, 900, false));
    }

    [Theory]
    [InlineData("report.txt", "report (2).txt")]
    [InlineData(".gitignore", ".gitignore (2)")]
    [InlineData("Archive", "Archive (2)")]
    [InlineData("archive.tar.gz", "archive.tar (2).gz")]
    public void KeepBothPreview_SkipsOccupiedNamesAndPreservesExtension(string name, string expected)
    {
        var calls = 0;
        Assert.Equal(expected, TransferConflictComparisonLoader.NextName(name, _ => ++calls == 1));
        Assert.Equal("", TransferConflictComparisonLoader.NextName(name, _ => true));
    }

    [Fact]
    public void KeepBothPreviewIsBoundedButNamingForAnActualOperationCanContinue()
    {
        var count = 0;
        PathExistence Busy(string name) => ++count < 50 ? PathExistence.Exists : PathExistence.Missing;
        Assert.Equal("", TransferConflictComparisonLoader.AvailableName("A.txt", Busy, default, preview: true));
        Assert.Equal(8, count);
        count = 0;
        Assert.Equal("A (50).txt", TransferConflictComparisonLoader.AvailableName("A.txt", Busy, default));
        Assert.Equal(50, count);
        Assert.Equal("", TransferConflictComparisonLoader.AvailableName("A.txt", _ => PathExistence.Unknown, default));
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => TransferConflictComparisonLoader.AvailableName("A", _ =>
        {
            stop.Cancel();
            return PathExistence.Exists;
        }, stop.Token));
    }

    [Fact]
    public void ConflictComparison_DoesNotClaimMatchingMetadataProvesMatchingContents()
    {
        var existing = new ConflictFileSnapshot("existing", "File", 123, DateTime.UnixEpoch);
        var incoming = existing with { Path = "incoming" };
        Assert.Contains("contents have not been compared", TransferConflictComparisonLoader.Compare(incoming, existing));
        Assert.Equal("Incoming item is newer", TransferConflictComparisonLoader.Compare(incoming with { ModifiedUtc = DateTime.UnixEpoch.AddSeconds(1) }, existing));
        Assert.Equal("Existing item is newer", TransferConflictComparisonLoader.Compare(incoming with { ModifiedUtc = DateTime.UnixEpoch.AddSeconds(-1) }, existing));
        Assert.Equal("Comparison unavailable", TransferConflictComparisonLoader.Compare(incoming with { ModifiedUtc = null }, existing));
    }

    [Fact]
    public void ConflictComparison_MapsNestedBackendConflictToTheActualSourceAndDestination()
    {
        var root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "sumafile-conflict-" + Guid.NewGuid().ToString("N")));
        try
        {
            var incomingFolder = Path.Combine(root, "incoming", "project");
            var destination = Path.Combine(root, "destination");
            var existingFolder = Path.Combine(destination, "project");
            Directory.CreateDirectory(incomingFolder);
            Directory.CreateDirectory(existingFolder);
            var incoming = Path.Combine(incomingFolder, "report.txt");
            var existing = Path.Combine(existingFolder, "report.txt");
            File.WriteAllText(incoming, "new content");
            File.WriteAllText(existing, "old");
            File.WriteAllText(Path.Combine(existingFolder, "report (1).txt"), "reserved");
            var comparison = Assert.Single(TransferConflictComparisonLoader.Load(
                [incomingFolder], destination, ["report.txt"], CancellationToken.None, existing));
            Assert.Equal(incoming, comparison.Incoming.Path);
            Assert.Equal(existing, comparison.Existing.Path);
            Assert.Equal(11, comparison.Incoming.Size);
            Assert.Equal(3, comparison.Existing.Size);
            Assert.Equal("report (2).txt", comparison.KeepBothName);
        }
        finally
        {
            Assert.StartsWith(Path.GetFullPath(Path.GetTempPath()), root, StringComparison.OrdinalIgnoreCase);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ConflictProbesAgreeOnNestedItemsAndRejectMissingDetailsOrAnUnrelatedTarget()
    {
        var root = Directory.CreateTempSubdirectory("sumafile-compare-").FullName;
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "source", "project")).FullName;
            var to = Directory.CreateDirectory(Path.Combine(root, "destination")).FullName;
            var folder = Directory.CreateDirectory(Path.Combine(to, "project")).FullName;
            var target = Path.Combine(folder, "photo.jpg");
            var source = Path.Combine(project, "photo.jpg");
            File.WriteAllText(source, "new photo");
            File.WriteAllText(target, "original");
            var probes = new PathProbe();
            async Task<TransferConflictComparison> Read() => Assert.Single(await TransferConflictComparisonLoader.LoadAsync(
                [project], to, ["photo.jpg"], TimeSpan.FromSeconds(2), default, target, probes: probes));
            var details = await Read();
            Assert.Equal(Assert.Single(TransferConflictComparisonLoader.Load([project], to, ["photo.jpg"], default, target)), details);
            Assert.True(details.CanReplace);
            Assert.False((details with { Incoming = details.Existing }).CanReplace);
            Assert.False((details with { Incoming = details.Incoming with { Kind = "Folder" } }).CanReplace);
            File.Delete(source);
            var gone = await Read();
            Assert.False(gone.CanReplace);
            Assert.False(gone.KnownTypes);
            File.WriteAllText(source, "new");
            File.Delete(target);
            Assert.False((await Read()).CanReplace);
            await Assert.ThrowsAsync<InvalidDataException>(() => TransferConflictComparisonLoader.LoadAsync(
                [project], to, [@"..\other\photo.jpg"], TimeSpan.FromSeconds(2), default));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AStalledSourceDoesNotKeepAConflictReaderOnTheDestination()
    {
        var probes = new PathProbe();
        var root = Directory.CreateTempSubdirectory("sumafile-isolation-").FullName;
        // Two independent simulated drive roots. No request reaches this
        // provider because both slots are occupied until the test is over.
        const string share = @"\\offline.invalid\Example";
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var occupied = 0;
        Task<int> Hold(CancellationToken _)
        {
            if (Interlocked.Increment(ref occupied) == 2) busy.SetResult();
            return release.Task;
        }
        var a = probes.RunAsync(share, Hold, TimeSpan.FromSeconds(10));
        var b = probes.RunAsync(share, Hold, TimeSpan.FromSeconds(10));
        try
        {
            await busy.Task.WaitAsync(TimeSpan.FromSeconds(3));
            File.WriteAllText(Path.Combine(root, "photo.jpg"), "saved");
            var source = Path.Combine(share, "photo.jpg");
            using var stop = new CancellationTokenSource();
            var first = TransferConflictComparisonLoader.LoadAsync([source], root, ["photo.jpg"],
                TimeSpan.FromSeconds(5), stop.Token, probes: probes);
            var second = TransferConflictComparisonLoader.LoadAsync([source], root, ["photo.jpg"],
                TimeSpan.FromSeconds(5), stop.Token, probes: probes);
            await Assert.ThrowsAsync<TimeoutException>(() => TransferConflictComparisonLoader.LoadAsync(
                [source], root, ["photo.jpg"], TimeSpan.FromMilliseconds(120), default, probes: probes));
            Assert.False(first.IsCompleted || second.IsCompleted);
            Assert.True(await probes.ReadAsync(root, () => Directory.Exists(root), TimeSpan.FromMilliseconds(800)));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
        }
        finally
        {
            release.TrySetResult(1);
            await Task.WhenAll(a, b);
            Directory.Delete(root, true);
        }
        Assert.Equal(0, probes.ActiveShares);
    }

    [Fact]
    public void PreviewChrome_RoundTripsPinCollapseAndChosenWidth()
    {
        var settings = new UiSettings { PreviewPinned = true, PreviewAutoCollapse = false, PreviewWidth = 420 };
        var columns = new ColumnLayout();
        var saved = WorkspaceChromeLayout.Capture(settings, columns, columns);
        var restored = System.Text.Json.JsonSerializer.Deserialize<WorkspaceChromeLayout>(System.Text.Json.JsonSerializer.Serialize(saved))!;
        var applied = new UiSettings();
        restored.Apply(applied, new ColumnLayout(), new ColumnLayout());
        Assert.True(applied.PreviewPinned);
        Assert.False(applied.PreviewAutoCollapse);
        Assert.Equal(420, applied.PreviewWidth);
    }

    [Theory]
    [InlineData("invoice.txt", "invoice_001.txt", 7, 0, 4)]
    [InlineData("old.txt", "new.txt", 0, 3, 3)]
    [InlineData("note.txt", "note.md", 5, 3, 2)]
    public void RenameHighlight_IdentifiesChangedTextWithoutMarkingSharedExtension(
        string before, string after, int start, int oldLength, int newLength)
    {
        Assert.Equal(new RenameNameChange(start, oldLength, start, newLength), Assert.Single(RenameNameChange.Between(before, after)));
    }

    [Fact]
    public void RenameHighlight_SkipsUnchangedMiddleTextAndPreservesUnicodeTextElements()
    {
        Assert.Empty(RenameNameChange.Between("same.txt", "same.txt"));
        Assert.Equal([new(0, 3, 0, 3), new(11, 3, 11, 3)], RenameNameChange.Between("old-middle-old.txt", "new-middle-new.txt"));
        Assert.Equal(new(1, 2, 1, 2), Assert.Single(RenameNameChange.Between("x😀.txt", "x😁.txt")));
        Assert.Equal(new(3, 2, 3, 1), Assert.Single(RenameNameChange.Between("cafe\u0301.txt", "café.txt")));
    }

    [Fact]
    public void SavedLayout_WithTheRetiredGitFlag_StillLoadsAndApplies()
    {
        // A layout stored before phase 4 carries "enableGitIntegration"; it is ignored when read.
        const string stored = """
            {
              "version": 1,
              "layouts": [
                {
                  "id": "old",
                  "name": "Old layout",
                  "createdAt": "2026-01-01T00:00:00+00:00",
                  "updatedAt": "2026-01-01T00:00:00+00:00",
                  "layout": {},
                  "chrome": {
                    "keepFoldersOnTop": false,
                    "enableGitIntegration": false,
                    "sidebarVisible": false,
                    "previewVisible": false,
                    "columnPreset": "details"
                  }
                }
              ]
            }
            """;
        var document = SavedWorkspaceLayoutsDocument.FromJson(stored);
        var layout = Assert.Single(document.Layouts);
        Assert.Equal("Old layout", layout.Name);
        Assert.NotNull(layout.Chrome);

        var settings = new UiSettings { KeepFoldersOnTop = true, SidebarVisible = true, PreviewVisible = true };
        layout.Chrome!.Apply(settings, new ColumnLayout(), new ColumnLayout());

        // Applying a layout changes chrome but leaves folders-on-top alone, as before.
        Assert.False(settings.SidebarVisible);
        Assert.False(settings.PreviewVisible);
        Assert.Equal("details", settings.ColumnPreset);
        Assert.True(settings.KeepFoldersOnTop);

        // Neither a re-saved document nor a fresh capture writes the retired flag.
        Assert.DoesNotContain("enableGitIntegration", document.ToJson(), StringComparison.OrdinalIgnoreCase);
        var columns = new ColumnLayout();
        var captured = System.Text.Json.JsonSerializer.Serialize(WorkspaceChromeLayout.Capture(settings, columns, columns));
        Assert.DoesNotContain("enableGitIntegration", captured, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuiltInProfiles_CarryNoGitFlag()
    {
        var profiles = WorkspaceProfileTemplates.All(@"C:\Users\Test");
        Assert.NotEmpty(profiles);
        foreach (var profile in profiles)
        {
            Assert.DoesNotContain(
                "enableGitIntegration",
                WorkspaceProfileExportDocument.ToJson(profile),
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void PluginSectionCollapse_RoundTripsThroughASavedLayout()
    {
        var settings = new UiSettings { CollapsedPluginSidebarSections = ["com.a.b:s"] };
        var columns = new ColumnLayout();
        var saved = WorkspaceChromeLayout.Capture(settings, columns, columns);
        var json = System.Text.Json.JsonSerializer.Serialize(saved);
        Assert.Contains("\"pluginSectionsCollapsed\":[\"com.a.b:s\"]", json, StringComparison.Ordinal);
        var restored = System.Text.Json.JsonSerializer.Deserialize<WorkspaceChromeLayout>(json)!;
        var applied = new UiSettings();
        restored.Apply(applied, new ColumnLayout(), new ColumnLayout());
        Assert.Equal(["com.a.b:s"], applied.CollapsedPluginSidebarSections);

        // The capture is a copy: collapsing another section later does not change the saved layout.
        settings.CollapsedPluginSidebarSections.Add("com.c.d:t");
        Assert.Equal(["com.a.b:s"], saved.CollapsedPluginSidebarSections);

        // A layout saved before the field existed restores an empty list.
        var legacy = System.Text.Json.JsonSerializer.Deserialize<WorkspaceChromeLayout>("""{ "tagsCollapsed": true }""")!;
        var legacyApplied = new UiSettings { CollapsedPluginSidebarSections = ["com.a.b:s"] };
        legacy.Apply(legacyApplied, new ColumnLayout(), new ColumnLayout());
        Assert.Empty(legacyApplied.CollapsedPluginSidebarSections);

        // Normalize drops empty and duplicate keys.
        var messy = new WorkspaceChromeLayout { CollapsedPluginSidebarSections = ["com.a.b:s", "", "  ", "com.a.b:s", "com.c.d:t"] };
        messy.Normalize();
        Assert.Equal(["com.a.b:s", "com.c.d:t"], messy.CollapsedPluginSidebarSections);
    }
}
