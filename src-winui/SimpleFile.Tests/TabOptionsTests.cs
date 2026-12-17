using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TabOptionsTests
{
    private static readonly TabOptions Studio = new("Studio", "#0D9488", true);

    private static async Task<ExplorerWorkspace> StartAsync(bool locked = true)
    {
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical());
        await workspace.InitializeAsync();
        await workspace.NavigateToAsync(@"C:\Users\test\Desktop");
        var first = workspace.Primary;
        Assert.True(workspace.CustomizeTab(first.Id, first.ActiveTabId!, first.Path, Studio with { Locked = locked }));
        return workspace;
    }

    [Fact]
    public async Task TabHeadersAndLayoutRemainConsistentWhileNavigationPublishesNewPaths()
    {
        var workspace = await StartAsync(locked: false);
        var pane = workspace.Primary;
        var initial = workspace.TabStrip(pane.Id);
        var original = Assert.Single(initial.Tabs);
        var full = workspace.CopyTab(pane.Id, original.Id)!;
        Assert.NotSame(full.History, pane.History);
        Assert.True(workspace.SetTabPinned(original.Id, pane.Id, true));
        Assert.True(workspace.CustomizeTab(pane.Id, original.Id, original.Path, TabOptions.Default));
        var writer = Task.Run(() =>
        {
            for (int i = 0; i < 3000; i++)
                lock (workspace.Gate)
                {
                    pane.Path = $@"C:\Folder-{i}";
                    pane.SyncActiveTab();
                }
        });
        for (int i = 0; i < 1000; i++)
        {
            var snapshot = workspace.TabStrip(pane.Id);
            var header = Assert.Single(snapshot.Tabs);
            Assert.Equal(header.Id, snapshot.ActiveTabId);
            Assert.Equal(PathRules.Basename(header.Path), header.Caption);
            Assert.True(header.Pinned);
            var saved = workspace.CaptureLayout().Primary;
            Assert.Equal(saved.Path, Assert.Single(saved.Tabs).Path);
        }
        await writer;
        Assert.Equal(@"C:\Folder-2999", workspace.TabPath(pane.Id, original.Id));
        Assert.Equal("Studio", original.Caption);
        Assert.False(original.Pinned);
        Assert.Equal(original.Path, full.Path);
        Assert.Equal(initial.ActiveTabId, original.Id);
        Assert.Equal(original, Assert.Single(initial.Tabs));
    }

    [Fact]
    public async Task LockKeepsHistoryAndPinWhileBrowsingContinuesSeparately()
    {
        var workspace = await StartAsync();
        var tab = Assert.Single(workspace.Primary.Tabs);
        var history = tab.History.ToArray();
        workspace.SetTabPinned(tab.Id, PaneId.Primary, true);
        await workspace.RefreshAsync();
        await workspace.SwitchToTabAsync(tab.Id, PaneId.Primary);
        await workspace.NavigateToAsync(tab.Path);
        Assert.Single(workspace.Primary.Tabs);
        await workspace.GoUpAsync();
        Assert.Equal(2, workspace.Primary.Tabs.Count);
        var preserved = workspace.Primary.Tabs[0];
        var next = workspace.Primary.Tabs[1];
        Assert.True(preserved.Pinned);
        Assert.Equal(history, preserved.History);
        Assert.Equal(Studio, preserved.Options);
        Assert.False(next.Pinned);
        Assert.Equal(TabOptions.Default, next.Options);
        Assert.Equal(next.Id, workspace.Primary.ActiveTabId);
        Assert.Equal(@"C:\Users\test", next.Path);
        await workspace.GoBackAsync();
        Assert.Equal(2, workspace.Primary.Tabs.Count);
        Assert.Equal(tab.Path, workspace.Primary.Path);
        Assert.Equal(next.Id, workspace.Primary.ActiveTabId);
    }

    [Fact]
    public async Task BackAndForwardForkOnlyWhenTheyWouldLeaveALockedFolder()
    {
        var workspace = await StartAsync();
        var original = workspace.Primary.ActiveTabId;
        await workspace.GoBackAsync();
        Assert.Equal(2, workspace.Primary.Tabs.Count);
        Assert.NotEqual(original, workspace.Primary.ActiveTabId);
        Assert.True(workspace.Primary.CanGoForward);
        var newId = workspace.Primary.ActiveTabId!;
        Assert.True(workspace.CustomizeTab(PaneId.Primary, newId, workspace.Primary.Path, Studio));
        await workspace.GoForwardAsync();
        Assert.Equal(3, workspace.Primary.Tabs.Count);
        Assert.NotEqual(newId, workspace.Primary.ActiveTabId);
        Assert.Equal(0, workspace.Primary.Tabs[1].HistoryIndex);
        Assert.Equal(1, workspace.Primary.Tabs[0].HistoryIndex);
    }

    [Fact]
    public async Task OptionsSurviveRenameOfCaptionNavigationLayoutAndReopen()
    {
        var workspace = await StartAsync(locked: false);
        await workspace.ToggleDualPaneAsync();
        await workspace.GoUpAsync(PaneId.Primary);
        var id = workspace.Primary.ActiveTabId!;
        Assert.False(workspace.CustomizeTab(PaneId.Primary, id, @"C:\old", TabOptions.Default));
        var layout = JsonSerializer.Deserialize<WorkspaceLayout>(JsonSerializer.Serialize(workspace.CaptureLayout()))!;
        await workspace.ApplyLayoutAsync(layout);
        Assert.Equal("Studio", workspace.Primary.Tabs.Single().Caption);
        Assert.Equal("test", workspace.Primary.Tabs.Single().Title);
        await workspace.OpenNewTabAsync(PaneId.Primary);
        await workspace.CloseTabAsync(id, PaneId.Primary);
        await workspace.ReopenClosedTabAsync();
        Assert.Equal("Studio", workspace.Primary.Tabs.Single(tab => tab.Id == id).Caption);
        Assert.Equal(Studio with { Locked = false }, workspace.LayoutForWindow(PaneId.Primary, id)!.Primary.Tabs.Single().Options);
    }

    [Fact]
    public async Task FindOpenTabMatchesTermsAcrossBothPanesAndAlwaysShowsTheRealPath()
    {
        var workspace = await StartAsync();
        await workspace.ToggleDualPaneAsync();
        var tabs = workspace.OpenTabs();
        Assert.Equal(2, tabs.Length);
        Assert.Single(tabs, tab => tab.Current);
        var result = Assert.Single(TabChoice.Filter(tabs, "  teal   lock desk STU  left "));
        Assert.Equal(@"C:\Users\test\Desktop", result.Path);
        Assert.Equal(PaneId.Primary, result.Pane);
        Assert.Equal(PaneId.Secondary, Assert.Single(TabChoice.Filter(tabs, "Right")).Pane);
        await workspace.ToggleDualPaneAsync();
        Assert.Single(workspace.OpenTabs());
    }

    [Fact]
    public void DirtyLayoutCannotSupplyAnUnsafeCaptionOrUnrecognizedColor()
    {
        Assert.Equal(TabOptions.Default, new TabOptions("test\u202efile", "red").Clean());
        Assert.Equal(TabOptions.Default, new TabOptions("a\nb", "#ffffff").Clean());
        Assert.Equal(TabOptions.Default, new TabOptions(new string('a', 65)).Clean());
        Assert.Equal("2019", new TabOptions(" 2019 ").Clean().Label);
    }
}
