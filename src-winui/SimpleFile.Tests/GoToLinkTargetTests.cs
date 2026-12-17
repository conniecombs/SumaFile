using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>Go to link target, through the workspace: the pane opens the target's folder and, for a file link, selects it.</summary>
public class GoToLinkTargetTests
{
    private static async Task<ExplorerWorkspace> WorkspaceWithLinksAsync()
    {
        var backend = FakeExplorerBackend.Typical();
        backend.Listings[@"C:\Users\test"].Entries.Add(new FileEntry
        {
            Name = "desk", Path = @"C:\Users\test\desk", IsDir = true, IsSymlink = true,
            SymlinkTarget = @"C:\Users\test\Desktop", LinkKind = "junction", LinkState = "ok",
        });
        backend.Listings[@"C:\Users\test"].Entries.Add(new FileEntry
        {
            Name = "shot-link.png", Path = @"C:\Users\test\shot-link.png", IsSymlink = true,
            SymlinkTarget = @"Desktop\shot.png", LinkKind = "symbolic-file", LinkState = "ok",
        });
        backend.Listings[@"C:\Users\test"].Entries.Add(new FileEntry
        {
            Name = "later-link.png", Path = @"C:\Users\test\later-link.png", IsSymlink = true,
            SymlinkTarget = @"C:\Users\test\Desktop\later.png", LinkKind = "symbolic-file", LinkState = "ok",
        });
        backend.Listings[@"C:\Users\test"].Entries.Add(new FileEntry
        {
            Name = "docs", Path = @"C:\Users\test\docs", IsDir = true, IsSymlink = true,
            SymlinkTarget = @"C:\Users\test\Locked", LinkKind = "junction", LinkState = "ok",
        });
        backend.ListDirectoryHandler = (path, _) => path.EndsWith("Locked", StringComparison.OrdinalIgnoreCase)
            ? throw new IpcException(Protocol.ErrApplication, "Access is denied. (os error 5)")
            : null;
        backend.Listings[@"C:\Users\test"].Entries.Add(new FileEntry
        {
            Name = "gone", Path = @"C:\Users\test\gone", IsDir = true, IsSymlink = true,
            SymlinkTarget = @"C:\Gone", LinkKind = "junction", LinkState = "broken",
        });
        var workspace = new ExplorerWorkspace(backend, new FileOperationService(new ConfigurableIpc()));
        await workspace.InitializeAsync();
        return workspace;
    }

    [Fact]
    public async Task GoToLinkTarget_OpensAFolderLinksTarget()
    {
        var workspace = await WorkspaceWithLinksAsync();

        await workspace.GoToLinkTargetAsync(PaneId.Primary, @"C:\Users\test\desk");

        Assert.Equal(@"C:\Users\test\Desktop", workspace.Pane(PaneId.Primary).Path);
    }

    [Fact]
    public async Task GoToLinkTarget_OpensAFileLinksFolderAndSelectsIt()
    {
        var workspace = await WorkspaceWithLinksAsync();

        await workspace.GoToLinkTargetAsync(PaneId.Primary, @"C:\Users\test\shot-link.png");

        Assert.Equal(@"C:\Users\test\Desktop", workspace.Pane(PaneId.Primary).Path);
        Assert.Equal(@"C:\Users\test\Desktop\shot.png", workspace.Pane(PaneId.Primary).SelectedPath);
    }

    /// <summary>A target the pane has not listed yet (a large folder fills after its first page) is still selected.</summary>
    [Fact]
    public async Task GoToLinkTarget_SelectsAFileLinksTargetThatIsNotListedYet()
    {
        var workspace = await WorkspaceWithLinksAsync();

        await workspace.GoToLinkTargetAsync(PaneId.Primary, @"C:\Users\test\later-link.png");

        Assert.Equal(@"C:\Users\test\Desktop\later.png", workspace.Pane(PaneId.Primary).SelectedPath);
    }

    [Fact]
    public async Task GoToLinkTarget_SaysWhenTheTargetsFolderCannotBeOpened()
    {
        var workspace = await WorkspaceWithLinksAsync();

        var said = await workspace.GoToLinkTargetAsync(PaneId.Primary, @"C:\Users\test\docs");

        Assert.DoesNotContain("Opened", said, StringComparison.Ordinal);
        Assert.Contains("Access is denied", said, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GoToLinkTarget_StaysWhenTheTargetIsMissing()
    {
        var workspace = await WorkspaceWithLinksAsync();

        var said = await workspace.GoToLinkTargetAsync(PaneId.Primary, @"C:\Users\test\gone");

        Assert.Equal(@"C:\Users\test", workspace.Pane(PaneId.Primary).Path);
        Assert.Equal(@"The link's target is missing: C:\Gone", said);
    }
}
