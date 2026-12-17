using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// The duplicate checker's options and results, apart from its window: what is asked of the file service, which
/// copies the selection rules choose, and the rule that one copy of every group always stays.
/// </summary>
public class DuplicateCheckerTests
{
    private static DuplicateCheckFile File(string path, ulong size, ulong modifiedMs, uint root = 0, bool fromCache = false) => new()
    {
        Path = path,
        Name = System.IO.Path.GetFileName(path.Replace('\\', '/')),
        Size = size,
        Modified = "2026-01-01 10:00",
        ModifiedMs = modifiedMs,
        Root = root,
        FromCache = fromCache,
    };

    private static DuplicateCheckGroup Group(string id, params DuplicateCheckFile[] files) => new()
    {
        Id = id,
        Hash = id + new string('0', 60),
        Size = files[0].Size,
        WastedBytes = files[0].Size * (ulong)(files.Length - 1),
        Confirmed = true,
        Files = [.. files],
    };

    /// <summary>
    /// Three groups: photos (three copies, the newest in Backup), a video (two copies), and a document whose copies
    /// are in Archive and Desk.
    /// </summary>
    private static DuplicateResults Results(params string[] protectedFolders) => new(new DuplicateCheckResult
    {
        MatchBy = "content",
        Roots = [@"C:\Photos", @"D:\Backup"],
        Groups =
        [
            Group("photo",
                File(@"C:\Photos\2025\IMG_0001.jpg", 4000, 100),
                File(@"C:\Photos\Camera Roll\copy of IMG_0001.jpg", 4000, 300),
                File(@"D:\Backup\IMG_0001.jpg", 4000, 200, root: 1, fromCache: true)),
            Group("video",
                File(@"C:\Photos\Holiday.mp4", 900_000, 500),
                File(@"D:\Backup\Videos\Holiday.mp4", 900_000, 400, root: 1)),
            Group("doc",
                File(@"C:\Photos\Archive\letter.pdf", 50, 10),
                File(@"C:\Photos\Desk\letter.pdf", 50, 20)),
        ],
    }, protectedFolders);

    private static string[] Selected(DuplicateResults results) =>
        [.. results.Groups.SelectMany(group => group.Files).Where(file => file.IsSelected).Select(file => file.Path)];

    [Fact]
    public void TheSummaryCountsGroupsFilesWhatCanBeFreedAndWhatIsSelected()
    {
        var results = Results();
        Assert.Equal(3, results.GroupCount);
        Assert.Equal(7, results.FileCount);
        Assert.Equal(4000UL * 2 + 900_000 + 50, results.ReclaimableBytes);
        Assert.Equal(0, results.SelectedCount);

        Assert.True(results.SetSelected(results.Groups[0].Files[0], true));
        Assert.True(results.SetSelected(results.Groups[1].Files[0], true));
        Assert.Equal(2, results.SelectedCount);
        Assert.Equal(904_000UL, results.SelectedBytes);
        Assert.True(results.SetSelected(results.Groups[1].Files[0], false));
        Assert.Equal(4000UL, results.SelectedBytes);
    }

    [Fact]
    public void OneCopyOfEveryGroupAlwaysStays()
    {
        var results = Results();
        var video = results.Groups[1];
        Assert.True(results.SetSelected(video.Files[0], true));
        // The last copy that is not selected cannot be.
        Assert.False(results.SetSelected(video.Files[1], true));
        Assert.False(video.Files[1].IsSelected);
        Assert.False(video.Files[1].CanSelect);
        Assert.True(results.SetSelected(video.Files[0], false));
        Assert.True(video.Files[1].CanSelect);

        // A pattern that takes every copy leaves the newest.
        Assert.Equal(3, results.SelectMatching("*"));
        foreach (var group in results.Groups)
        {
            Assert.Single(group.Files, file => !file.IsSelected);
        }

        Assert.DoesNotContain(@"C:\Photos\Camera Roll\copy of IMG_0001.jpg", Selected(results));
    }

    [Fact]
    public void KeepNewestOldestOrShortestPathSelectsEveryOtherCopy()
    {
        var results = Results();
        results.Keep(DuplicateKeepRule.Newest);
        Assert.Equal(
            [@"C:\Photos\2025\IMG_0001.jpg", @"D:\Backup\IMG_0001.jpg", @"D:\Backup\Videos\Holiday.mp4", @"C:\Photos\Archive\letter.pdf"],
            Selected(results));

        results.Keep(DuplicateKeepRule.Oldest);
        Assert.Equal(
            [@"C:\Photos\Camera Roll\copy of IMG_0001.jpg", @"D:\Backup\IMG_0001.jpg", @"C:\Photos\Holiday.mp4", @"C:\Photos\Desk\letter.pdf"],
            Selected(results));

        results.Keep(DuplicateKeepRule.ShortestPath);
        Assert.Equal(
            [@"C:\Photos\2025\IMG_0001.jpg", @"C:\Photos\Camera Roll\copy of IMG_0001.jpg", @"D:\Backup\Videos\Holiday.mp4", @"C:\Photos\Archive\letter.pdf"],
            Selected(results));
    }

    [Fact]
    public void KeepTheCopiesInAFolderLeavesGroupsWithoutOneThereAsTheyAre()
    {
        var results = Results();
        results.SetSelected(results.Groups[2].Files[1], true);
        var changed = results.Keep(DuplicateKeepRule.InFolder, @"D:\Backup");
        Assert.Equal(2, changed);
        Assert.Equal(
            [@"C:\Photos\2025\IMG_0001.jpg", @"C:\Photos\Camera Roll\copy of IMG_0001.jpg", @"C:\Photos\Holiday.mp4", @"C:\Photos\Desk\letter.pdf"],
            Selected(results));
        // A folder is a folder, not the start of a name.
        Assert.Equal(0, Results().Keep(DuplicateKeepRule.InFolder, @"D:\Back"));
        Assert.Equal(2, Results().Keep(DuplicateKeepRule.InFolder, @"d:\backup\"));
    }

    [Fact]
    public void ARuleCanBeAppliedToOneGroupAndOneCopyCanBeKeptAlone()
    {
        var results = Results();
        Assert.Equal(1, results.Keep(DuplicateKeepRule.Oldest, only: results.Groups[1]));
        Assert.Equal([@"C:\Photos\Holiday.mp4"], Selected(results));

        results.KeepOnly(results.Groups[0].Files[2]);
        Assert.Equal(
            [@"C:\Photos\2025\IMG_0001.jpg", @"C:\Photos\Camera Roll\copy of IMG_0001.jpg", @"C:\Photos\Holiday.mp4"],
            Selected(results));
        // Keeping a copy alone where the others are protected selects nothing of them.
        var guarded = Results(@"C:\Photos\Camera Roll");
        guarded.KeepOnly(guarded.Groups[0].Files[0]);
        Assert.Equal([@"D:\Backup\IMG_0001.jpg"], Selected(guarded));
    }

    [Fact]
    public void NothingInAProtectedFolderIsEverSelected()
    {
        var results = Results(@"D:\Backup");
        var backup = results.Groups.SelectMany(group => group.Files).Where(file => file.Path.StartsWith(@"D:\Backup", StringComparison.Ordinal)).ToArray();
        Assert.All(backup, file => Assert.True(file.IsProtected));
        Assert.All(backup, file => Assert.False(file.CanSelect));
        Assert.False(results.SetSelected(backup[0], true));

        results.Keep(DuplicateKeepRule.Oldest);
        Assert.DoesNotContain(Selected(results), path => path.StartsWith(@"D:\Backup", StringComparison.Ordinal));
        results.SelectMatching("*.jpg");
        Assert.DoesNotContain(Selected(results), path => path.StartsWith(@"D:\Backup", StringComparison.Ordinal));

        // Protecting a folder later takes its files out of the selection.
        var later = Results();
        later.Keep(DuplicateKeepRule.Newest);
        later.SetProtectedFolders([@"C:\Photos\2025"]);
        Assert.DoesNotContain(@"C:\Photos\2025\IMG_0001.jpg", Selected(later));
        Assert.Equal(Selected(later).Length, later.SelectedCount);
    }

    [Fact]
    public void GroupsMatchedByNameCanBeLookedAtButNotSelected()
    {
        var results = new DuplicateResults(new DuplicateCheckResult
        {
            MatchBy = "size_and_name",
            Groups = [new DuplicateCheckGroup { Id = "n", Hash = "", Size = 10, Confirmed = false, Files = [File(@"C:\a\x.txt", 10, 1), File(@"C:\b\x.txt", 10, 2)] }],
        }, []);
        Assert.False(results.CanAct);
        Assert.False(results.SetSelected(results.Groups[0].Files[0], true));
        Assert.Equal(0, results.Keep(DuplicateKeepRule.Newest));
        Assert.Equal(0, results.SelectedCount);
    }

    [Fact]
    public void RowsAreTheGroupsInTheChosenOrderEachFollowedByItsFiles()
    {
        var results = Results();
        var rows = results.Rows(DuplicateSort.ReclaimableSpace, "");
        Assert.Equal(10, rows.Count);
        Assert.IsType<DuplicateGroupItem>(rows[0]);
        Assert.Equal("video", ((DuplicateGroupItem)rows[0]).Id);
        Assert.IsType<DuplicateFileItem>(rows[1]);

        // By the name of a group's first file: Holiday, IMG_0001, letter.
        Assert.Equal(["video", "photo", "doc"], results.Rows(DuplicateSort.Name, "").OfType<DuplicateGroupItem>().Select(group => group.Id));
        // By the number of copies; a tie by the space it frees.
        Assert.Equal(["photo", "video", "doc"], results.Rows(DuplicateSort.Copies, "").OfType<DuplicateGroupItem>().Select(group => group.Id));
        // By the size of one copy.
        Assert.Equal(["video", "photo", "doc"], results.Rows(DuplicateSort.FileSize, "").OfType<DuplicateGroupItem>().Select(group => group.Id));

        // A filter keeps the groups with a file whose name or folder has the text, all of their files shown.
        var filtered = results.Rows(DuplicateSort.ReclaimableSpace, "holiday");
        Assert.Equal(3, filtered.Count);
        Assert.Equal("video", ((DuplicateGroupItem)filtered[0]).Id);
        Assert.Empty(results.Rows(DuplicateSort.ReclaimableSpace, "nothing like this"));
    }

    [Fact]
    public void TheListExportsAsCsvThatASpreadsheetReadsAsText()
    {
        var results = Results();
        results.Keep(DuplicateKeepRule.Newest);
        var csv = results.ToCsv().Split("\r\n");
        Assert.Equal("Group,Size (bytes),Path,Modified,Selected", csv[0]);
        // A field is quoted only when it has to be: a comma, a quote or a line break in it.
        Assert.Contains("1,4000,C:\\Photos\\Camera Roll\\copy of IMG_0001.jpg,2026-01-01 10:00,no", csv);
        Assert.Contains("1,4000,C:\\Photos\\2025\\IMG_0001.jpg,2026-01-01 10:00,yes", csv);

        // A name a spreadsheet would take for a formula is not one.
        var risky = new DuplicateResults(new DuplicateCheckResult
        {
            MatchBy = "content",
            Groups = [Group("r", File("=HYPERLINK(1).txt", 5, 1), File("@cmd, \"quoted\".txt", 5, 2))],
        }, []);
        var lines = risky.ToCsv().Split("\r\n");
        Assert.Contains("1,5,'=HYPERLINK(1).txt,2026-01-01 10:00,no", lines);
        Assert.Contains("1,5,\"'@cmd, \"\"quoted\"\".txt\",2026-01-01 10:00,no", lines);
    }

    /// <summary>
    /// The groups are checked before a confirmation is asked for and again after it is given (F11 of the audit of
    /// 2026-12-09): both times, what goes on is exactly the groups that passed, and a group without an answer did
    /// not pass.
    /// </summary>
    [Fact]
    public void OnlyTheGroupsThatPassedTheirCheckGoOn()
    {
        DuplicateGroupToCheck Group(string name) => new() { Hash = name, ActOn = [new DuplicateFileAsScanned { Path = name }] };
        DuplicateGroupToCheck[] groups = [Group("a"), Group("b"), Group("c"), Group("d")];
        DuplicateGroupCheck[] checks =
        [
            new() { Ok = true },
            new() { Ok = false, Reason = "b has changed since the scan" },
            new() { Ok = false },
        ];

        var (passed, reasons) = DuplicateResults.Passing(groups, checks);

        Assert.Equal(["a"], passed.Select(group => group.Hash));
        Assert.Equal(["b has changed since the scan", "it could not be checked", "it could not be checked"], reasons);
        Assert.Empty(DuplicateResults.Passing(groups, []).Passed);
        Assert.Empty(DuplicateResults.Passing([], checks).Reasons);
    }

    [Fact]
    public void TheCheckBeforeAnActionNamesWhatStaysWhatGoesAndWhatIsReadAgain()
    {
        var results = Results();
        results.SetSelected(results.Groups[0].Files[2], true);
        var groups = results.ToVerify();
        var photo = Assert.Single(groups);
        Assert.Equal(results.Groups[0].Hash, photo.Hash);
        Assert.Equal([@"C:\Photos\2025\IMG_0001.jpg", @"C:\Photos\Camera Roll\copy of IMG_0001.jpg"], photo.Keep.Select(file => file.Path));
        var act = Assert.Single(photo.ActOn);
        Assert.Equal(@"D:\Backup\IMG_0001.jpg", act.Path);
        Assert.Equal(200UL, act.ModifiedMs);
        Assert.Equal(4000UL, act.Size);
        Assert.True(act.CheckContent);
        Assert.All(photo.Keep, file => Assert.True(file.CheckContent));
        var screen = Assert.Single(results.ToVerify(checkContent: false));
        Assert.All(screen.ActOn.Concat(screen.Keep), file => Assert.False(file.CheckContent));
    }

    [Fact]
    public void PermanentFallbackNeverAddsAnUnconfirmedGroupOrANameDifferingOnlyByCase()
    {
        var results = Results();
        results.Keep(DuplicateKeepRule.Newest);
        var groups = results.ToVerify();
        var confirmed = groups[0].ActOn.Select(file => file.Path).ToArray();
        Assert.Same(groups[0], Assert.Single(DuplicateResults.ConfirmedTargets(groups, confirmed)));
        Assert.Empty(DuplicateResults.ConfirmedTargets(groups[1..], confirmed));
        Assert.Empty(DuplicateResults.ConfirmedTargets(groups, confirmed.Take(1)));
        Assert.Empty(DuplicateResults.ConfirmedTargets(groups, confirmed.Select(path => path.ToUpperInvariant())));
    }

    private sealed class RemovalIpc : NullIpc
    {
        public PathOutcome[] Outcomes { get; set; } = [];
        public List<(bool Permanent, string Id)> Requests { get; } = [];

        public override Task<PathOutcome[]> DuplicateRemoveAsync(
            DuplicateGroupToCheck[] groups, bool permanent, string operationId, CancellationToken ct = default)
        {
            Assert.Equal(groups.SelectMany(group => group.ActOn).Select(file => file.Path), Outcomes.Select(item => item.Path));
            Requests.Add((permanent, operationId));
            return Task.FromResult(Outcomes);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellationAfterOneRemovalDoesNotAllowPermanentFallback(bool permanent)
    {
        using var cancellation = new CancellationTokenSource();
        var ipc = new ConfigurableIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var results = Results();
        results.Keep(DuplicateKeepRule.Newest);
        var group = results.ToVerify()[0];
        ipc.DuplicateRemoveHandler = (groups, delete, _, receiptToken) =>
        {
            Assert.Equal(permanent, delete);
            Assert.False(receiptToken.CanBeCanceled);
            var files = Assert.Single(groups).ActOn;
            cancellation.Cancel();
            return Task.FromResult<PathOutcome[]>([
                new() { Path = files[0].Path },
                new() { Path = files[1].Path, Error = Protocol.PrefixTrashUnavailable + " no bin" },
            ]);
        };
        var stopped = await Assert.ThrowsAsync<DuplicateRemovalCancelledException>(
            () => workspace.RemoveDuplicatesAsync([group], permanent, cancellation.Token));
        Assert.Equal(1, stopped.Completed);
        Assert.Equal(2, stopped.Requested);
        Assert.Equal(0, stopped.Undoable);
        Assert.Contains("no bin", stopped.Failure);
        Assert.False(workspace.Undo.CanUndo);
    }

    [Fact]
    public async Task OnlyAnUnavailableBinForEveryDuplicateAllowsFallbackAndPartialSuccessHasUndo()
    {
        var ipc = new RemovalIpc();
        var workspace = new ExplorerWorkspace(FakeExplorerBackend.Typical(), new FileOperationService(ipc));
        await workspace.InitializeAsync();
        var results = Results();
        results.Keep(DuplicateKeepRule.Newest);
        DuplicateGroupToCheck[] groups = [results.ToVerify()[0]];
        ipc.Outcomes = groups[0].ActOn.Select(file => new PathOutcome
        {
            Path = file.Path,
            Error = Protocol.PrefixTrashUnavailable + " no bin",
        }).ToArray();

        Task<int> Recycle() => workspace.RemoveDuplicatesAsync(groups, false, CancellationToken.None);
        Assert.True(FileOperationService.IsTrashUnavailable(await Assert.ThrowsAsync<IpcException>(Recycle)));
        ipc.Outcomes[0].Error = "keeper changed";
        Assert.False(FileOperationService.IsTrashUnavailable(await Assert.ThrowsAsync<IpcException>(Recycle)));
        Assert.False(workspace.Undo.CanUndo);

        ipc.Outcomes[0].Error = null;
        ipc.Outcomes[0].Result = @"C:\$Recycle.Bin\S-1\$Rphoto";
        Assert.False(FileOperationService.IsTrashUnavailable(await Assert.ThrowsAsync<IpcException>(Recycle)));
        Assert.True(workspace.Undo.CanUndo);
        Assert.All(ipc.Requests, request => Assert.False(request.Permanent));

        var stopped = await Assert.ThrowsAsync<DeleteStoppedException>(() =>
            workspace.RemoveDuplicatesAsync(groups, true, CancellationToken.None));
        Assert.Equal(1, stopped.Deleted);
        Assert.True(ipc.Requests[^1].Permanent);
        Assert.Equal(4, ipc.Requests.Select(request => request.Id).Distinct().Count());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            workspace.RemoveDuplicatesAsync(groups, true, new CancellationToken(true)));
        Assert.Equal(4, ipc.Requests.Count);
    }

    [Fact]
    public void TheFoldersOfferedForKeepInFolderAreTheScannedFoldersThenTheOnesWithMostCopies()
    {
        var results = new DuplicateResults(new DuplicateCheckResult
        {
            MatchBy = "content",
            Roots = [@"C:\Photos"],
            Groups =
            [
                Group("a", File(@"C:\Photos\Old\a.jpg", 5, 1), File(@"C:\Photos\New\a.jpg", 5, 2)),
                Group("b", File(@"C:\Photos\Old\b.jpg", 6, 1), File(@"C:\Photos\New\b.jpg", 6, 2), File(@"C:\Photos\Old\c.jpg", 6, 3)),
            ],
        }, []);
        Assert.Equal([@"C:\Photos", @"C:\Photos\Old", @"C:\Photos\New"], results.FoldersByCount(5));
        Assert.Equal([@"C:\Photos", @"C:\Photos\Old"], results.FoldersByCount(2));
    }
}

public class DuplicateCheckerOptionsTests
{
    [Fact]
    public void TheUsualOptionsAskForWhatTheScanDidBefore()
    {
        var options = new DuplicateCheckerOptions();
        var scan = options.ToScanOptions([@"C:\Photos"], isNetwork: false);
        Assert.Equal([@"C:\Photos"], scan.Directories!);
        Assert.Equal(1024UL, scan.MinSize);
        Assert.Null(scan.MaxSize);
        Assert.Null(scan.MaxDepth);
        Assert.Equal("content", scan.MatchBy);
        Assert.Equal(64UL * 1024, scan.PartialHashBytes);
        Assert.True(scan.UseCache);
        Assert.Null(scan.IncludeExtensions);
        Assert.Null(scan.NetworkMode);
        Assert.False(scan.SkipHidden);
    }

    [Fact]
    public void EveryOptionReachesTheScan()
    {
        var options = new DuplicateCheckerOptions
        {
            MinSizeKb = 0,
            IncludeEmpty = true,
            MaxSizeMb = 2,
            LimitDepth = true,
            MaxDepth = 3,
            SkipPatterns = "@eaDir; #recycle\r\n*.tmp",
            FileTypes = "photos",
            SkipExtensions = ".bak, tmp",
            SkipHidden = true,
            FollowLinks = true,
            AcrossFoldersOnly = true,
            MatchBy = "name",
            QuickCheckKb = 256,
            NetworkMode = "on",
            UseCache = false,
        };
        var scan = options.ToScanOptions([@"C:\Photos", @"D:\Backup"], isNetwork: false);
        Assert.Equal([@"C:\Photos", @"D:\Backup"], scan.Directories!);
        Assert.Equal(0UL, scan.MinSize);
        Assert.Equal(2UL * 1024 * 1024, scan.MaxSize);
        Assert.Equal(3, scan.MaxDepth);
        Assert.Equal(["@eaDir", "#recycle", "*.tmp"], scan.ExcludePatterns!);
        Assert.Contains("jpg", scan.IncludeExtensions!);
        Assert.Contains("heic", scan.IncludeExtensions!);
        Assert.Equal(["bak", "tmp"], scan.ExcludeExtensions!);
        Assert.True(scan.SkipHidden);
        Assert.True(scan.FollowLinks);
        Assert.True(scan.AcrossFoldersOnly);
        Assert.Equal("name", scan.MatchBy);
        Assert.Equal(256UL * 1024, scan.PartialHashBytes);
        Assert.True(scan.NetworkMode);
        Assert.False(scan.UseCache);

        var custom = new DuplicateCheckerOptions { FileTypes = "custom", CustomExtensions = "*.RAW; .cr2" };
        Assert.Equal(["raw", "cr2"], custom.ToScanOptions([@"C:\x"], false).IncludeExtensions!);
    }

    [Fact]
    public void ANetworkFolderStartsWithTheNetworkDefaultsUntilOptionsAreSaved()
    {
        var fresh = DuplicateCheckerOptions.Parse(null, isNetwork: true);
        Assert.Equal(64, fresh.MinSizeKb);
        Assert.Contains("@eaDir", fresh.SkipPatterns, StringComparison.Ordinal);
        var saved = DuplicateCheckerOptions.Parse(new DuplicateCheckerOptions { MinSizeKb = 5 }.ToJson(), isNetwork: true);
        Assert.Equal(5, saved.MinSizeKb);
    }

    [Fact]
    public void SavedOptionsAreReadBackAndNonsenseIsNot()
    {
        var options = new DuplicateCheckerOptions
        {
            MinSizeKb = 12,
            MatchBy = "size_and_name",
            FileTypes = "videos",
            ProtectedFolders = [@"D:\Keep"],
            Action = "hardlink",
            Sort = "name",
            WindowWidth = 1200,
            WindowHeight = 800,
        };
        var back = DuplicateCheckerOptions.Parse(options.ToJson(), isNetwork: false);
        Assert.Equal(12, back.MinSizeKb);
        Assert.Equal("size_and_name", back.MatchBy);
        Assert.Equal("videos", back.FileTypes);
        Assert.Equal([@"D:\Keep"], back.ProtectedFolders);
        Assert.Equal("hardlink", back.Action);
        Assert.Equal("name", back.Sort);
        Assert.Equal(1200, back.WindowWidth);

        foreach (var nonsense in new[] { "", "not json", "[]", "{\"matchBy\":\"everything\",\"minSizeKb\":-5,\"quickCheckKb\":999999,\"action\":\"format\",\"maxDepth\":-1,\"windowWidth\":99999}" })
        {
            var read = DuplicateCheckerOptions.Parse(nonsense, isNetwork: false);
            Assert.Equal("content", read.MatchBy);
            Assert.True(read.MinSizeKb >= 0);
            Assert.InRange(read.QuickCheckKb, 4, 16 * 1024);
            Assert.Equal("recycle", read.Action);
            Assert.True(read.MaxDepth >= 0);
            Assert.InRange(read.WindowWidth, 0, 4000);
        }
    }
}
