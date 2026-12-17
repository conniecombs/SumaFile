using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ProfileTransferTests
{
    private static WorkspaceProfile Template() =>
        WorkspaceProfileTemplates.Find(WorkspaceProfileTemplates.TransferId, @"D:\Private\Exports")!.Clone();

    [Fact]
    public void OldExportsAreDetachedAndCannotResetOrMislabelTabs()
    {
        var original = Template();
        var tab = original.Layout.Primary.Tabs[0];
        tab.Title = "An unrelated place";
        tab.Options = new("An unrelated place", "#8B5CF6", true);
        tab.History.Add(@"C:\Not for sharing");
        original.SourceProfileId = WorkspaceProfileTemplates.MinimalId;
        var imported = ProfileTransfer.Parse(WorkspaceProfileExportDocument.ToJson(original));
        Assert.False(imported.IsBuiltIn);
        Assert.NotEqual(original.Id, imported.Id);
        Assert.True(imported.CanDelete);
        Assert.False(imported.CanReset);
        Assert.True(imported.Layout.DualPaneEnabled);
        var first = Assert.Single(imported.Layout.Primary.Tabs);
        Assert.NotEqual(tab.Id, first.Id);
        Assert.Equal(first.Id, imported.Layout.Primary.ActiveTabId);
        Assert.Equal("Exports", first.Title);
        Assert.Equal(new TabOptions("", "#8B5CF6", true), first.Options);
        Assert.Equal([tab.Path], first.History);
        Assert.Equal([tab.Path], ProfileTransfer.Locations(imported));
        Assert.Equal(2, tab.History.Count);
    }

    [Fact]
    public void PortableLayoutStripsPathsAndLinksWhileRetainingColumnWidths()
    {
        var original = Template();
        original.Layout.LinkedFolders = new(@"D:\Private", @"\\server\Private");
        original.Chrome!.ColumnWidths["size"] = 130;
        var json = ProfileTransfer.Export(original, false);
        Assert.DoesNotContain("Private", json);
        var imported = ProfileTransfer.Parse(json);
        Assert.Empty(ProfileTransfer.Locations(imported));
        Assert.Null(imported.Layout.LinkedFolders);
        Assert.Null(imported.Layout.Primary.ActiveTabId);
        Assert.Equal(130, imported.Chrome!.ColumnWidths["size"]);
        Assert.Equal(original.Layout.Primary.View, imported.Layout.Primary.View);
        Assert.Equal(original.Layout.Secondary.IconSize, imported.Layout.Secondary.IconSize);
        Assert.Single(original.Layout.Primary.Tabs);
    }

    [Fact]
    public void LinkedFoldersAndHiddenTabLocationsAreIncludedInReview()
    {
        var original = Template();
        original.Layout.LinkedFolders = new(@"D:\Private", @"\\server\Private");
        original.Layout.Secondary.Tabs.Add(new() { Id = "pinned", Path = @"E:\Shared", Pinned = true });
        var json = ProfileTransfer.Export(original, true);
        var imported = ProfileTransfer.Parse(json);
        Assert.Equal(original.Layout.LinkedFolders, imported.Layout.LinkedFolders);
        var paths = ProfileTransfer.Locations(imported);
        Assert.Equal(4, paths.Count);
        Assert.Contains(@"\\server\Private", paths);
        Assert.Contains(@"E:\Shared", paths);
        Assert.True(imported.Layout.Secondary.Tabs[1].Pinned);
    }

    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{"version":1,"profile":{"layout":{}}}""")]
    [InlineData("""{"format":"sumafile.workspace-profile","version":2,"profile":{"layout":{}}}""")]
    [InlineData("""{"format":"sumafile.workspace-profile","version":1,"profile":{"name":"External","layout":{"primary":null}}}""")]
    [InlineData("""{"format":"sumafile.workspace-profile","version":1,"profile":{"name":"Demo","layout":{},"run":"no"}}""")]
    [InlineData("""{"format":"sumafile.workspace-profile","version":1,"profile":{"name":"Demo","name":"Other","layout":{}}}""")]
    [InlineData("""{"format":null,"version":1,"profile":null}""")]
    public void MalformedOrUnexpectedEnvelopeIsRejected(string data) =>
        Assert.Throws<InvalidDataException>(() => ProfileTransfer.Parse(data));

    [Theory]
    [InlineData(@"\\.\C:\Device")]
    [InlineData(@"\\?\GLOBALROOT\Device")]
    [InlineData(@"//./C:/Dev")]
    [InlineData(@"\\server")]
    [InlineData(@"C:\Local\..\Documents")]
    [InlineData(@"D:\file:stream")]
    [InlineData(@"D:\NUL")]
    [InlineData("relative")]
    [InlineData("https://example.invalid/")]
    public void ImportRefusesUnexpectedLocations(string path)
    {
        var profile = Template();
        profile.Layout.Secondary.Tabs[0].Path = path;
        Assert.Throws<InvalidDataException>(() => ProfileTransfer.Parse(WorkspaceProfileExportDocument.ToJson(profile)));
    }

    [Theory]
    [InlineData("folder.sumafile-profile.json", "folder")]
    [InlineData("name.json", "name")]
    [InlineData("CON", "_CON")]
    [InlineData("..", "SumaFile profile")]
    [InlineData("Profile: 1", "Profile- 1")]
    public void PickerGetsOneFileStem(string input, string expected) =>
        Assert.Equal(expected, ProfileTransfer.SuggestedName(input));

    [Fact]
    public async Task ImportsStayDistinctAcrossWindowsAndLeaveActiveProfileAlone()
    {
        var service = new FileOperationService(new ConfigurableIpc());
        var backend = new FakeExplorerBackend();
        var first = new ExplorerWorkspace(backend, service);
        var second = new ExplorerWorkspace(backend, service);
        var previous = await first.SaveWorkspaceProfileAsync("Existing");
        var saved = await Task.WhenAll(first.ImportWorkspaceProfileAsync(Template(), true),
            second.ImportWorkspaceProfileAsync(Template(), false));
        Assert.Equal(2, saved.Select(p => p.Id).Distinct().Count());
        Assert.Equal(["Transfer 2", "Transfer 3"], saved.Select(p => p.Name).Order());
        var profiles = await first.ListWorkspaceProfilesAsync();
        Assert.Equal(previous.Id, first.ActiveProfileId);
        Assert.Equal(3, profiles.Count(p => !p.IsBuiltIn));
        Assert.Equal(0, backend.ListDirectoryCalls);
        Assert.NotEmpty(ProfileTransfer.Locations(saved[0]));
        Assert.Empty(ProfileTransfer.Locations(saved[1]));
    }

    [Fact]
    public async Task ImportDoesNotReplaceAnUnreadableLibrary()
    {
        var ipc = new ConfigurableIpc();
        ipc.Settings[WorkspaceProfilesDocument.SettingsKey] = "broken";
        var workspace = new ExplorerWorkspace(new FakeExplorerBackend(), new FileOperationService(ipc));
        await Assert.ThrowsAsync<InvalidDataException>(() => workspace.ImportWorkspaceProfileAsync(Template(), false));
        Assert.Equal("broken", ipc.Settings[WorkspaceProfilesDocument.SettingsKey]);
    }

    [Fact]
    public async Task FileReadsAreBoundedAndSupportUtf8Bom()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, ProfileTransfer.Export(Template(), true), new System.Text.UTF8Encoding(true));
            Assert.Equal("Transfer", ProfileTransfer.Read(file).Name);
            using (var stream = File.OpenWrite(file)) stream.SetLength(ProfileTransfer.MaximumBytes + 1);
            Assert.Throws<InvalidDataException>(() => ProfileTransfer.Read(file));
            Assert.Throws<OperationCanceledException>(() => ProfileTransfer.Read(file, new CancellationToken(true)));
        }
        finally { File.Delete(file); }
    }
}
