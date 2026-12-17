using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;
using DriveInfo = SimpleFile.Ipc.DriveInfo;

namespace SimpleFile.Tests;

/// <summary>Paste as: which kinds fit what was copied, and what each link is called.</summary>
public class LinkPasteTests
{
    private static DriveInfo? Drive(string path) => path.ToUpperInvariant()[..2] switch
    {
        "C:" => new DriveInfo { Path = @"C:\", FileSystem = "NTFS", DriveType = "Fixed" },
        "D:" => new DriveInfo { Path = @"D:\", FileSystem = "NTFS", DriveType = "Fixed" },
        "E:" => new DriveInfo { Path = @"E:\", FileSystem = "exFAT", DriveType = "Removable" },
        _ => null,
    };

    private static string? Reason(string kind, ClipboardOperation operation, string[] sources, bool[]? folders, string destination) =>
        LinkPaste.MenuReason(kind, operation, sources, folders, destination, Drive);

    [Fact]
    public void MenuReason_ACutIsNotPastedAsLinks()
    {
        foreach (var kind in new[] { "hard", "symbolic", "junction" })
        {
            Assert.Equal("Paste as needs copied items, not cut ones", Reason(kind, ClipboardOperation.Cut, [@"C:\a.txt"], [false], @"C:\Work"));
        }
    }

    [Fact]
    public void MenuReason_HardLinksAreForFiles()
    {
        Assert.Equal("Hard links are for files", Reason("hard", ClipboardOperation.Copy, [@"C:\Data"], [true], @"C:\Work"));
    }

    [Fact]
    public void MenuReason_HardLinksAreForFilesOnTheSameDrive()
    {
        Assert.Equal("Hard links are for files on the same drive", Reason("hard", ClipboardOperation.Copy, [@"D:\a.txt"], [false], @"C:\Work"));
        Assert.Equal("Hard links are for files on the same drive", Reason("hard", ClipboardOperation.Copy, [@"C:\a.txt"], [false], @"\\nas\share\Work"));
    }

    [Fact]
    public void MenuReason_HardLinksNeedAnNtfsDrive()
    {
        Assert.Equal("Hard links need an NTFS drive", Reason("hard", ClipboardOperation.Copy, [@"E:\a.txt"], [false], @"E:\Work"));
    }

    [Fact]
    public void MenuReason_JunctionsAreForFolders()
    {
        Assert.Equal("Junctions are for folders", Reason("junction", ClipboardOperation.Copy, [@"C:\a.txt", @"C:\b.txt"], [false, false], @"C:\Work"));
    }

    [Fact]
    public void MenuReason_NoJunctionOnAShare()
    {
        Assert.Equal("A junction cannot be made on a network share.", Reason("junction", ClipboardOperation.Copy, [@"C:\Data"], [true], @"\\nas\share\Work"));
    }

    [Fact]
    public void MenuReason_IsNullWhenSomethingFits()
    {
        // A file and a folder: the hard link fits the file, the junction the folder.
        Assert.Null(Reason("hard", ClipboardOperation.Copy, [@"C:\Data", @"C:\a.txt"], [true, false], @"C:\Work"));
        Assert.Null(Reason("junction", ClipboardOperation.Copy, [@"C:\Data", @"C:\a.txt"], [true, false], @"C:\Work"));
        Assert.Null(Reason("symbolic", ClipboardOperation.Copy, [@"\\nas\share\a.txt"], [false], @"C:\Work"));
        // Not knowing file from folder (copied in another program), nothing is greyed for it.
        Assert.Null(Reason("junction", ClipboardOperation.Copy, [@"C:\a.txt"], null, @"C:\Work"));
        Assert.Null(Reason("hard", ClipboardOperation.Copy, [@"C:\Data"], null, @"C:\Work"));
    }

    [Fact]
    public void Plan_NamesEachLinkAfterItsTarget_AndMarksTakenNames()
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"C:\Work\a.txt" };

        var planned = LinkPaste.Plan("hard", [@"C:\Data\a.txt", @"C:\Data\b.txt", @"C:\Other\b.txt"], [false, false, false], @"C:\Work", taken.Contains);

        Assert.Equal(
            [
                new PlannedLink(new LinkRequest("hard", @"C:\Data\a.txt", @"C:\Work\a.txt"), NameTaken: true, Refusal: null),
                new PlannedLink(new LinkRequest("hard", @"C:\Data\b.txt", @"C:\Work\b.txt"), NameTaken: false, Refusal: null),
                // Two targets with one name: the second takes the name the first was given.
                new PlannedLink(new LinkRequest("hard", @"C:\Other\b.txt", @"C:\Work\b.txt"), NameTaken: true, Refusal: null),
            ],
            planned);
    }

    [Fact]
    public void Plan_RefusesALinkInsideTheFolderItPointsTo()
    {
        var into = LinkPaste.Plan("junction", [@"C:\Data", @"C:\Other"], [true, true], @"C:\Data", _ => false);
        Assert.Equal("A link inside the folder it points to would make a loop.", into[0].Refusal);
        Assert.Null(into[1].Refusal);
        var below = LinkPaste.Plan("symbolic", [@"C:\Data"], [true], @"C:\Data\Sub", _ => false);
        Assert.Equal("A link inside the folder it points to would make a loop.", below[0].Refusal);
        // A file's folder is no loop.
        Assert.Null(LinkPaste.Plan("hard", [@"C:\Data\a.txt"], [false], @"C:\Data", _ => false)[0].Refusal);
    }

    [Fact]
    public async Task PasteAs_ReportsEachItemThatCannotBeLinked_AndMakesTheRest()
    {
        var made = new List<string>();
        var ipc = new ConfigurableIpc
        {
            CreateLinkHandler = (kind, target, linkPath, _) =>
            {
                made.Add(linkPath);
                return Task.FromResult(new CreatedLink { Path = linkPath, Identity = "id-" + linkPath });
            },
        };
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();

        var planned = LinkPaste.Plan("junction", [@"C:\Users\test\Desktop", @"C:\Users\test\notes.txt"], [true, false], @"C:\Users\test\Links", _ => false);
        var refused = Assert.Single(planned, link => link.Refusal is not null);
        Assert.Equal(("Junctions are for folders.", @"C:\Users\test\notes.txt"), (refused.Refusal, refused.Request.Target));

        var outcome = await workspace.CreateLinksAsync(PaneId.Primary, [.. planned.Where(link => link.Refusal is null).Select(link => link.Request)]);

        Assert.Equal([@"C:\Users\test\Links\Desktop"], made);
        Assert.Single(outcome.Made);
    }
}
