using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// Links made from the app: each request is sent on its own, one failure does not stop the rest, and the batch is one
/// Undo entry that checks each name's identity before it sends the link to the Recycle Bin.
/// </summary>
public class UndoCreateLinkTests
{
    private sealed class Links
    {
        public Dictionary<string, string> Identity { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<string> Trashed { get; } = [];
        public List<string> Made { get; } = [];
        public bool BinGivesNoPath { get; set; }
        public ConfigurableIpc Ipc { get; } = new();

        public Links()
        {
            var next = 0;
            Ipc.CreateLinkHandler = (kind, target, linkPath, _) =>
            {
                if (target.EndsWith(".refused", StringComparison.Ordinal))
                {
                    throw new IpcException(Protocol.ErrApplication, "Hard links are for files.");
                }

                Made.Add(linkPath);
                Identity[linkPath] = $"link-{++next}";
                return Task.FromResult(new CreatedLink { Path = linkPath, Identity = Identity[linkPath] });
            };
            Ipc.FileIdentityHandler = (path, _) => Task.FromResult(Identity.TryGetValue(path, out var id) ? id : null);
            Ipc.MoveToTrashHandler = (paths, _) =>
            {
                Trashed.AddRange(paths);
                foreach (var path in paths) Identity.Remove(path);
                return Task.FromResult(BinGivesNoPath ? [] : paths.Select(path => @"C:\$Recycle.Bin\S-1\$R" + PathRules.Basename(path)).ToArray());
            };
        }
    }

    private static async Task<ExplorerWorkspace> WorkspaceAsync(Links links)
    {
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(links.Ipc));
        await workspace.InitializeAsync();
        return workspace;
    }

    private static readonly LinkRequest[] Two =
    [
        new("junction", @"C:\Users\test\Desktop", @"C:\Users\test\desk"),
        new("hard", @"C:\Users\test\notes.txt", @"C:\Users\test\notes (2).txt"),
    ];

    [Fact]
    public async Task CreateLinks_MakesTheRestWhenOneFails()
    {
        var links = new Links();
        var workspace = await WorkspaceAsync(links);

        var outcome = await workspace.CreateLinksAsync(PaneId.Primary,
        [
            Two[0],
            new("hard", @"C:\Users\test\Desktop.refused", @"C:\Users\test\Desktop link"),
            Two[1],
        ]);

        Assert.Equal([@"C:\Users\test\desk", @"C:\Users\test\notes (2).txt"], outcome.Made.Select(made => made.Path));
        var refused = Assert.Single(outcome.NotMade);
        Assert.Equal(("Hard links are for files.", false, false), (refused.Message, refused.NeedsElevation, refused.NameTaken));
    }

    [Fact]
    public async Task CreateLinks_SaysWhatATakenNameAndAMissingRightAre()
    {
        var links = new Links();
        links.Ipc.CreateLinkHandler = (_, _, linkPath, _) => linkPath.EndsWith("taken", StringComparison.Ordinal)
            ? throw new IpcException(Protocol.ErrApplication, $"CONFLICT: destination already exists: {linkPath}")
            : throw new IpcException(Protocol.ErrApplication, "NEEDS_ELEVATION: Symbolic links need Developer Mode on this PC (Settings > System > For developers).");
        var workspace = await WorkspaceAsync(links);

        var outcome = await workspace.CreateLinksAsync(PaneId.Primary,
        [
            new("hard", @"C:\Users\test\notes.txt", @"C:\Users\test\taken"),
            new("symbolic", @"C:\Users\test\notes.txt", @"C:\Users\test\link"),
        ]);

        Assert.Empty(outcome.Made);
        Assert.Equal((true, false, @"The name is taken: C:\Users\test\taken"), (outcome.NotMade[0].NameTaken, outcome.NotMade[0].NeedsElevation, outcome.NotMade[0].Message));
        Assert.Equal((false, true), (outcome.NotMade[1].NameTaken, outcome.NotMade[1].NeedsElevation));
        Assert.StartsWith("Symbolic links need Developer Mode", outcome.NotMade[1].Message, StringComparison.Ordinal);
        Assert.False(workspace.Undo.CanUndo, "nothing made, nothing to undo");
    }

    [Fact]
    public async Task CreateLinks_PushesOneUndoEntryForTheBatch()
    {
        var links = new Links();
        var workspace = await WorkspaceAsync(links);

        await workspace.CreateLinksAsync(PaneId.Primary, Two);

        Assert.Equal("Create 2 links", workspace.Undo.NextUndo?.Description);
        await workspace.Undo.UndoAsync();
        Assert.False(workspace.Undo.CanUndo);
    }

    [Fact]
    public async Task UndoCreateLinks_RecyclesEachLinkAfterItsIdentityCheck()
    {
        var links = new Links();
        var workspace = await WorkspaceAsync(links);
        await workspace.CreateLinksAsync(PaneId.Primary, Two);

        await workspace.Undo.UndoAsync();

        Assert.Equal([@"C:\Users\test\desk", @"C:\Users\test\notes (2).txt"], links.Trashed);
        Assert.Null(workspace.Undo.LastNotice);
    }

    [Fact]
    public async Task UndoCreateLinks_LeavesANameThatHoldsAnotherItem()
    {
        var links = new Links();
        var workspace = await WorkspaceAsync(links);
        await workspace.CreateLinksAsync(PaneId.Primary, Two);
        links.Identity[@"C:\Users\test\desk"] = "another-item";

        await workspace.Undo.UndoAsync();

        Assert.Equal([@"C:\Users\test\notes (2).txt"], links.Trashed);
        Assert.Contains("desk", workspace.Undo.LastNotice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RedoCreateLinks_MakesTheLinksAgain()
    {
        var links = new Links { BinGivesNoPath = true };
        var workspace = await WorkspaceAsync(links);
        await workspace.CreateLinksAsync(PaneId.Primary, Two);
        await workspace.Undo.UndoAsync();
        links.Made.Clear();

        await workspace.Undo.RedoAsync();

        Assert.Equal([@"C:\Users\test\desk", @"C:\Users\test\notes (2).txt"], links.Made);
        Assert.True(workspace.Undo.CanUndo);
    }
}
