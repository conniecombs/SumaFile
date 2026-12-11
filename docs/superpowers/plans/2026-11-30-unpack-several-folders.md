# Unpack Several Folders at Once Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** "Unpack folder here" works for any number of selected folders as one action with one Undo, and asks once, before anything moves, what to do with names that collide.

**Architecture:** A pure planner in `SimpleFile.Core` turns the listed folders and the names beside them into exact moves, given the user's answer about collisions. The workspace controller lists, asks, moves everything with the file service's move of exact pairs (`MoveItemsAsync`), removes the folders that are then empty and pushes one Undo entry. The app only orders the selection, shows the question and the result.

**Tech Stack:** C# (.NET 10), `SimpleFile.Core` (no WinUI types), WinUI 3 in `SimpleFile.App`, xUnit in `SimpleFile.Tests`. No Rust or IPC change.

**Spec:** `docs/superpowers/specs/2026-11-30-unpack-several-folders-design.md`

## Global Constraints

- All work on `WorkingBranch`; no push to `main`, no pull request, no force-push, no rebase of pushed commits.
- Test first: every behaviour below has a test that is seen to fail before the code is written.
- No new NuGet package. `SimpleFile.Core` and `SimpleFile.Ipc` stay free of WinUI types.
- Nothing is added to start-up; the 50 ms start-up budget is not raised.
- Names are compared with `StringComparison.OrdinalIgnoreCase`. A file name is at most 255 UTF-16 units.
- The separator of "folder's name in front" is `" - "`: `Album 3 - cover.jpg`.
- A folder is removed only when it is empty (`RemoveFolderIfEmptyAsync`), never with a delete.
- C# tests: `npm run check:winui` on Windows. In the Linux development container they run through the session's test harness, where 65 known Windows-only tests fail as the baseline; the app's code is type-checked there against stubs.
- Commits end with the session's two trailer lines.

## Review Focus

Inputs the spec implies that are most likely to bite a person. Each has a test in the task named.

1. **Names that differ only in case** (`Cover.JPG` and `cover.jpg`): they collide, and a generated name never equals a taken one in another case. Task 1.
2. **An item named like a selected folder** (`Album\Album`, or `A\B` while `B` is selected): a collision, because the name is taken when the item moves. Task 1, and with real folders in Task 3.
3. **A generated name that is itself taken, or too long** (the prefixed name exists already; a 250-character name): numbered instead, and left in its folder when no name fits. Task 1.
4. **A move that fails for some items, or is cancelled half-way:** what moved is in the one Undo step, a folder with something left stays, the message says so. Task 3.
5. **Undo after the user changed things** (an unpacked item was deleted; the removed folder's name is a folder again): the rest is put back, into the folder that is there. Task 3.

---

### Task 1: The planner

**Files:**
- Create: `src-winui/SimpleFile.Core/UnpackPlanner.cs`
- Test: `src-winui/SimpleFile.Tests/UnpackPlannerTests.cs`

**Interfaces:**
- Produces (namespace `SimpleFile.Core`):

```csharp
public enum UnpackCollisionAnswer { FolderNameInFront, KeepBothNumbered, LeaveInFolders }

/// A selected folder and the names of what is directly inside it, in listing order.
public sealed record UnpackFolderListing(string Path, IReadOnlyList<string> ItemNames);

public sealed record UnpackMove(string Source, string Destination);

/// What the question shows: how many items collide, and the first colliding name with the selected folders that hold it.
public sealed record UnpackCollisions(int ItemCount, string ExampleName, IReadOnlyList<string> ExampleFolders);

/// Moves in folder order, then listing order. Left: sources that stay because of the answer or because no name fits.
public sealed record UnpackPlan(IReadOnlyList<UnpackMove> Moves, IReadOnlyList<string> Left);

public static class UnpackPlanner
{
    public const int LongestName = 255;
    public const string Separator = " - ";
    public static UnpackCollisions? Collisions(IReadOnlyList<UnpackFolderListing> folders, IReadOnlyCollection<string> namesBeside);
    public static UnpackPlan Plan(string parent, IReadOnlyList<UnpackFolderListing> folders, IReadOnlyCollection<string> namesBeside, UnpackCollisionAnswer answer);
}
```

- `namesBeside` is every name in the parent folder, the selected folders' own names included.
- An item collides when its name equals an item's name in another selected folder, or a name in `namesBeside`.
- Rules of `Plan`: items that do not collide keep their names, and those names are reserved before any name is generated. Then, in folder order:
  - `FolderNameInFront`: `<folder name> - <name>`; when that is taken or longer than `LongestName`, `TransferConflictComparison.NextName` of the prefixed name when it fits, else of the plain name; when no candidate fits `LongestName`, the item is `Left`.
  - `KeepBothNumbered`: the plain name when it is still free, else `NextName` of it; `Left` when that does not fit.
  - `LeaveInFolders`: every colliding item is `Left`.
  - "Taken" means in `namesBeside`, reserved, or given to an earlier item, compared without case.
- Paths are joined with `PathRules.JoinPath`; a folder's name is `PathRules.Basename(folder.Path)`.

- [ ] **Step 1: Write the failing tests**

```csharp
public class UnpackPlannerTests
{
    private const string Parent = @"D:\Music";
    private static UnpackFolderListing F(string name, params string[] items) => new(Parent + @"\" + name, items);
    private static string In(string folder, string name) => Parent + @"\" + folder + @"\" + name;
    private static string Up(string name) => Parent + @"\" + name;
    private static readonly string[] Beside = ["Album 1", "Album 2", "Album 3", "notes.txt"];
    private static UnpackMove M(string folder, string name, string becomes) => new(In(folder, name), Up(becomes));

    [Fact] public void WithoutCollisionsEverythingKeepsItsName()
    {
        UnpackFolderListing[] folders = [F("Album 1", "a.mp3"), F("Album 2", "b.mp3")];
        Assert.Null(UnpackPlanner.Collisions(folders, Beside));
        foreach (var answer in Enum.GetValues<UnpackCollisionAnswer>())
        {
            var plan = UnpackPlanner.Plan(Parent, folders, Beside, answer);
            Assert.Equal([M("Album 1", "a.mp3", "a.mp3"), M("Album 2", "b.mp3", "b.mp3")], plan.Moves);
            Assert.Empty(plan.Left);
        }
    }

    [Fact] public void TheSameNameInTwoFoldersCollides_WhateverItsCase()
    {
        var found = UnpackPlanner.Collisions(
            [F("Album 1", "a.mp3", "cover.jpg"), F("Album 2", "cover.jpg"), F("Album 3", "Cover.JPG")], Beside);
        Assert.Equal(new UnpackCollisions(3, "cover.jpg", ["Album 1", "Album 2", "Album 3"]), found, Same);
    }

    [Fact] public void ANameAlreadyBesideTheFoldersCollides()
    {
        var found = UnpackPlanner.Collisions([F("Album 1", "NOTES.txt")], Beside);
        Assert.Equal(new UnpackCollisions(1, "NOTES.txt", ["Album 1"]), found, Same);
    }

    [Fact] public void TheNameOfASelectedFolderCollides()
    {
        var found = UnpackPlanner.Collisions([F("Album 1", "Album 1"), F("Album 2", "album 3", "x.txt")], Beside);
        Assert.Equal(2, found!.ItemCount);
    }

    [Fact] public void FolderNameInFront_RenamesEveryItemOfACollisionAndNothingElse()
    {
        var plan = UnpackPlanner.Plan(Parent,
            [F("Album 1", "a.mp3", "cover.jpg"), F("Album 2", "cover.jpg", "notes.txt"), F("Album 3", "Cover.JPG")],
            Beside, UnpackCollisionAnswer.FolderNameInFront);
        Assert.Equal(
        [
            M("Album 1", "a.mp3", "a.mp3"), M("Album 1", "cover.jpg", "Album 1 - cover.jpg"),
            M("Album 2", "cover.jpg", "Album 2 - cover.jpg"), M("Album 2", "notes.txt", "Album 2 - notes.txt"),
            M("Album 3", "Cover.JPG", "Album 3 - Cover.JPG"),
        ], plan.Moves);
        Assert.Empty(plan.Left);
    }

    [Fact] public void FolderNameInFront_NumbersANameThatIsTakenEvenSo()
    {
        // "Album 2 - cover.jpg" is a real file in Album 1, collides with nothing and keeps its name.
        var plan = UnpackPlanner.Plan(Parent,
            [F("Album 1", "cover.jpg", "Album 2 - cover.jpg"), F("Album 2", "cover.jpg")],
            Beside, UnpackCollisionAnswer.FolderNameInFront);
        Assert.Contains(M("Album 1", "Album 2 - cover.jpg", "Album 2 - cover.jpg"), plan.Moves);
        Assert.Contains(M("Album 2", "cover.jpg", "Album 2 - cover (1).jpg"), plan.Moves);
    }

    [Theory]
    [InlineData(245, "prefixed")]   // "Album 1 - " is 10: 255 fits
    [InlineData(246, "numbered")]   // 256 does not; the plain name numbered (250) does
    [InlineData(253, "left")]       // neither fits
    public void FolderNameInFront_ANameTooLongIsNumberedOrLeft(int length, string expected)
    {
        var name = new string('n', length - 4) + ".jpg";
        var plan = UnpackPlanner.Plan(Parent, [F("Album 1", name), F("Album 2", name)],
            Beside, UnpackCollisionAnswer.FolderNameInFront);
        var first = plan.Moves.FirstOrDefault(move => move.Source == In("Album 1", name));
        switch (expected)
        {
            case "prefixed": Assert.Equal(Up("Album 1 - " + name), first!.Destination); break;
            case "numbered": Assert.Equal(Up(new string('n', length - 4) + " (1).jpg"), first!.Destination); break;
            default: Assert.Null(first); Assert.Contains(In("Album 1", name), plan.Left); break;
        }
        Assert.All(plan.Moves, move => Assert.True(PathRules.Basename(move.Destination).Length <= UnpackPlanner.LongestName));
    }

    [Fact] public void KeepBothNumbered_TheFirstFolderKeepsThePlainName()
    {
        var plan = UnpackPlanner.Plan(Parent,
            [F("Album 1", "cover.jpg"), F("Album 2", "cover.jpg", "notes.txt"), F("Album 3", "Cover.JPG")],
            Beside, UnpackCollisionAnswer.KeepBothNumbered);
        Assert.Equal(
        [
            M("Album 1", "cover.jpg", "cover.jpg"), M("Album 2", "cover.jpg", "cover (1).jpg"),
            M("Album 2", "notes.txt", "notes (1).txt"), M("Album 3", "Cover.JPG", "Cover (2).JPG"),
        ], plan.Moves);
    }

    [Fact] public void KeepBothNumbered_NeverTakesANameAnotherItemKeeps()
    {
        var plan = UnpackPlanner.Plan(Parent, [F("Album 1", "x (1).txt"), F("Album 2", "x.txt"), F("Album 3", "x.txt")],
            Beside, UnpackCollisionAnswer.KeepBothNumbered);
        Assert.Equal(
            [M("Album 1", "x (1).txt", "x (1).txt"), M("Album 2", "x.txt", "x.txt"), M("Album 3", "x.txt", "x (2).txt")],
            plan.Moves);
    }

    [Fact] public void LeaveInFolders_MovesNothingOfACollision()
    {
        var plan = UnpackPlanner.Plan(Parent, [F("Album 1", "a.mp3", "cover.jpg"), F("Album 2", "cover.jpg")],
            Beside, UnpackCollisionAnswer.LeaveInFolders);
        Assert.Equal([M("Album 1", "a.mp3", "a.mp3")], plan.Moves);
        Assert.Equal([In("Album 1", "cover.jpg"), In("Album 2", "cover.jpg")], plan.Left);
    }

    [Theory]
    [InlineData(UnpackCollisionAnswer.FolderNameInFront, "Album - Album")]
    [InlineData(UnpackCollisionAnswer.KeepBothNumbered, "Album (1)")]
    public void AnItemNamedLikeItsOwnFolderIsACollision(UnpackCollisionAnswer answer, string becomes)
    {
        var folder = new UnpackFolderListing(Up("Album"), ["Album", "x.txt"]);
        var plan = UnpackPlanner.Plan(Parent, [folder], ["Album"], answer);
        Assert.Equal([new UnpackMove(In("Album", "Album"), Up(becomes)), M("Album", "x.txt", "x.txt")], plan.Moves);
    }

    [Fact] public void AnEmptyFolderHasNothingToMove()
    {
        Assert.Null(UnpackPlanner.Collisions([F("Album 1")], Beside));
        Assert.Empty(UnpackPlanner.Plan(Parent, [F("Album 1")], Beside, UnpackCollisionAnswer.FolderNameInFront).Moves);
    }

    // Records with a list inside compare by reference: compare what they hold.
    private static readonly IEqualityComparer<UnpackCollisions?> Same = EqualityComparer<UnpackCollisions?>.Create(
        (a, b) => a is not null && b is not null && a.ItemCount == b.ItemCount && a.ExampleName == b.ExampleName
            && a.ExampleFolders.SequenceEqual(b.ExampleFolders));
}
```

- [ ] **Step 2:** Run `dotnet test src-winui/SimpleFile.Tests --filter "FullyQualifiedName~UnpackPlannerTests"`. Expected: FAIL to build (`UnpackPlanner` not found).
- [ ] **Step 3:** Implement `UnpackPlanner` in `UnpackPlanner.cs` with the signatures and rules above.
- [ ] **Step 4:** Run the same command. Expected: PASS, 15 tests (the theories count their rows).
- [ ] **Step 5:** Commit: `Unpack: a planner for several folders and the names that collide`.

### Task 2: The texts

**Files:**
- Create: `src-winui/SimpleFile.Core/UnpackText.cs`
- Test: `src-winui/SimpleFile.Tests/UnpackTextTests.cs`

**Interfaces:**
- Consumes: `UnpackCollisions`, `UnpackCollisionAnswer`, `UnpackPlanner.Separator`, `TransferConflictComparison.NextName`.
- Produces:

```csharp
/// What an unpack did. Remaining: the selected folders that are still there, in the order given.
public sealed record UnpackOutcome(int Folders, IReadOnlyList<string> Remaining, int LeftForNames, int NotMoved, bool Cancelled);

public static class UnpackText
{
    public static string MenuLabel(int folders);          // "Unpack folder here" | "Unpack 5 folders here"
    public static string Title(int folders);              // "Unpack folder" | "Unpack 5 folders" (the dialog and the Undo entry)
    public static string Question(UnpackCollisions collisions);
    public static string OptionLabel(UnpackCollisionAnswer answer);
    public static string OptionExample(UnpackCollisionAnswer answer, UnpackCollisions collisions);
    public static string? Result(UnpackOutcome outcome);  // null: everything was unpacked
}
```

- Exact strings:
  - `Question`: one item: `1 item has a name that is already taken: cover.jpg (in Album 1).`; more: `12 items have names that are already taken, for example cover.jpg (in Album 1, Album 2 and Album 3).` Folders in brackets: one `Album 1`; two `Album 1 and Album 2`; three `Album 1, Album 2 and Album 3`; more than three `Album 1, Album 2 and 3 more folders`.
  - `OptionLabel`: `Put the folder's name in front`, `Keep both, numbered`, `Leave them in their folders`.
  - `OptionExample`: `Album 1 - cover.jpg` (first example folder, separator, example name); `cover (1).jpg` (`NextName` of the example name); empty for `LeaveInFolders`.
  - `Result`: null when `Remaining` is empty and nothing was cancelled. Otherwise sentences joined by a space: `3 of 5 folders were unpacked.` (one folder: `The folder was not unpacked.`); when `LeftForNames > 0`: `4 items were left in their folders because their names are taken.` / `1 item was left in its folder because its name is taken.`; when `NotMoved > 0`: `2 items could not be moved.` / `1 item could not be moved.`; when `Cancelled`: `The unpack was stopped.`; last, `Still there: Album 2, Album 4.` with up to three folder names and then `and N more`.

- [ ] **Step 1:** Write `UnpackTextTests` with one fact per string above (each singular and plural, the four folder-list lengths, both examples, `Result` null, `Result` with every part at once: `2 of 5 folders were unpacked. 4 items were left in their folders because their names are taken. 1 item could not be moved. The unpack was stopped. Still there: Album 2, Album 4, Album 5.`).
- [ ] **Step 2:** Run with filter `UnpackTextTests`. Expected: FAIL to build.
- [ ] **Step 3:** Implement `UnpackText` and `UnpackOutcome`.
- [ ] **Step 4:** Run. Expected: PASS.
- [ ] **Step 5:** Commit: `Unpack: the texts of the menu, the question and the result`.

### Task 3: The action, with one Undo

**Files:**
- Modify: `src-winui/SimpleFile.Core/WorkspaceControllers/WorkspaceFileOpsController.cs` (`UnpackFolderAsync` and below)
- Modify: `src-winui/SimpleFile.Core/ExplorerWorkspace.FileOps.cs`
- Create: `src-winui/SimpleFile.Tests/UnpackFoldersTests.cs`
- Modify: `src-winui/SimpleFile.Tests/PackFolderRemovalTests.cs` (its four Flatten tests move to the new method)

**Interfaces:**
- Consumes: Task 1 and Task 2; `FileOperationService.MoveItemsAsync(TransferItemRequest[] items, string destination, ...)`, `TransferOperationException.Outcome` (`Committed`, `Failed`), `TransferCanceledException.Committed`, `RemoveFolderIfEmptyAsync`, `NativePath.ExistsNoFollow`, `ArchivePaths.IsInsideArchivePath`.
- Produces, on `ExplorerWorkspace` (replacing `UnpackFolderAsync(string, CancellationToken)`):

```csharp
public Task<UnpackOutcome> UnpackFoldersAsync(
    IReadOnlyList<string> folders,
    Func<UnpackCollisions, Task<UnpackCollisionAnswer?>> askAboutCollisions,
    CancellationToken cancellationToken = default);
```

- Behaviour, in order:
  1. Nothing selected, or folders with different parents: return `new UnpackOutcome(0, [], 0, 0, false)` and change nothing.
  2. Inside an archive (`IsInsideArchivePath` of the first folder): one folder runs today's code unchanged (kept as a private method, moving with `MoveAsync` and "keep-both", no question) and returns `new UnpackOutcome(1, [], 0, 0, false)`; several throw `InvalidOperationException("Several folders inside an archive cannot be unpacked at once.")`.
  3. List each folder and the parent (`workspace.Backend.ListDirectoryAsync`). `UnpackPlanner.Collisions`; when not null, `await askAboutCollisions(collisions)`; a null answer returns `new UnpackOutcome(folders.Count, folders, 0, 0, true)` with nothing moved and no Undo entry. Without collisions the answer is `KeepBothNumbered` and nobody is asked.
  4. `UnpackPlanner.Plan`, then one `MoveItemsAsync` with every move as `{ Source, Destination, Action = "error" }` and the parent as destination. `TransferOperationException` and `TransferCanceledException` are caught: what they report as committed counts as moved. A move the service did not report as committed counts as not moved.
  5. `RemoveFolderIfEmptyAsync` for each selected folder.
  6. One `UndoEntry` when at least one item moved or one folder was removed: `Description = UnpackText.Title(folders.Count)`.
     - Undo: make again each removed folder that is not there (`CreateFolderAsync`; one that is there again is used as it is), then one `MoveItemsAsync` moving every committed item that is still where the unpack put it (`NativePath.ExistsNoFollow`) back to its original path with `"error"`; then nothing else.
     - Redo: one `MoveItemsAsync` with the same moves for the items that are back in their folders, then `RemoveFolderIfEmptyAsync` again.
  7. `RefreshAffectedPanesAsync([parent, .. folders])`, and return the outcome: `Remaining` = the selected folders not removed, `LeftForNames` = `plan.Left.Count`, `NotMoved` = planned moves not committed, `Cancelled` = the move was cancelled.

- [ ] **Step 1: Write the failing tests** in `UnpackFoldersTests` (real temporary folders; a `ConfigurableIpc` whose `MoveItemsWithProgressHandler` moves each item to its exact destination with `Directory.Move` and fails the test on an existing destination, and whose `CreateDirectoryHandler` creates the folder; the listing handler of `PackFolderRemovalTests`). One fact each:
  - `SeveralFoldersAreUnpackedByOneMoveAndRemoved`: three folders, no collision: one `MoveItems` call, every file in the parent, the three folders gone, outcome `Remaining` empty.
  - `OneUndoPutsEveryItemBackIntoItsFolder`: after the above, `workspace.Undo.UndoAsync()` once: the folders are back with their files, the parent holds nothing else, the Undo stack is empty; `RedoAsync()` unpacks again.
  - `ACollisionIsAskedAboutOnce_BeforeAnythingMoves`: two folders with `cover.jpg`: the callback is called once, with `ItemCount == 2`, and at that moment both files are still in their folders.
  - `TheAnswerDecidesTheNames` (theory over the three answers): `Album 1 - cover.jpg` and `Album 2 - cover.jpg`; `cover.jpg` and `cover (1).jpg`; both left, both folders `Remaining`, `LeftForNames == 2`.
  - `UndoGivesAnItemItsOwnNameBack`: after "folder's name in front", Undo: `Album 1\cover.jpg` and `Album 2\cover.jpg` again.
  - `CancellingTheQuestionChangesNothing`: the callback returns null: nothing moved, no Undo entry, `Cancelled`.
  - `AFolderThatHoldsAFolderOfItsOwnNameIsUnpacked`: `Album\Album\x.txt` with "folder's name in front": the parent holds `Album - Album\x.txt`, and `Album` is gone.
  - `AnItemThatCannotBeMovedStaysWithItsFolder_AndTheRestIsOneUndo`: the handler throws `TransferOperationException` whose outcome commits all but `stuck.txt`: its folder stays with it, the others are gone, `NotMoved == 1`, and Undo restores the rest.
  - `ACancelledMoveKeepsWhatMovedInTheUndoStep`: the handler throws `TransferCanceledException` after two items: `Cancelled`, and Undo puts those two back.
  - `UndoSkipsAnItemThatIsGoneAndUsesAFolderThatIsThereAgain`: after an unpack, delete one unpacked file and create a folder with a removed folder's name: Undo puts the rest back and does not throw.
  - `AnEmptyFolderIsRemoved`, `FoldersWithDifferentParentsAreRefused`, `OneFolderInsideAnArchiveIsUnpackedAsBefore`, `SeveralFoldersInsideAnArchiveAreRefused`.
  - Change the four `Flatten_…` and `…OfFlatten_…` tests of `PackFolderRemovalTests` to call `UnpackFoldersAsync([folder], _ => throw new InvalidOperationException("not asked"))`, with a `MoveItemsWithProgressHandler` that leaves `LeaveBehind` out of what it reports.
- [ ] **Step 2:** Run with filter `UnpackFoldersTests|PackFolderRemovalTests`. Expected: FAIL to build (`UnpackFoldersAsync` not found).
- [ ] **Step 3:** Implement the method in the controller and the wrapper in `ExplorerWorkspace.FileOps.cs`; remove the public `UnpackFolderAsync`.
- [ ] **Step 4:** Run the two test classes, then the whole C# suite. Expected: PASS; the suite at its baseline.
- [ ] **Step 5:** Commit: `Unpack: several folders as one action with one Undo`.

### Task 4: The menu, the question and the window

**Files:**
- Modify: `src-winui/SimpleFile.Core/ContextMenuBuilder.cs` (`ContextMenuRequest`, `Build`, `ArchiveMenu`)
- Modify: `src-winui/SimpleFile.App/MainWindow.Commands.cs` (`BuildContextMenuRequest`, the `ctx-unpack` case)
- Modify: `src-winui/SimpleFile.App/MainWindow.Transfer.cs` (`UnpackSelectedFolderAsync` becomes `UnpackSelectedFoldersAsync`)
- Modify: `src-winui/SimpleFile.Tests/ContextMenuBuilderTests.cs`
- Create: `src-winui/SimpleFile.Tests/UnpackFoldersShapeTests.cs`

**Interfaces:**
- Consumes: `ExplorerWorkspace.UnpackFoldersAsync`, `UnpackText`, `UnpackCollisionAnswer`.
- Produces: `ContextMenuRequest.SelectionInsideArchive` (`bool`, set by the app from `ArchivePaths.IsInsideArchivePath` of the pane's path). `ctx-unpack` is enabled when `SelectionCount >= 1 && FolderSelectionCount == SelectionCount && (SelectionCount == 1 || !SelectionInsideArchive)`, and its label is `UnpackText.MenuLabel(Math.Max(1, FolderSelectionCount))`.
- The window: `UnpackSelectedFoldersAsync` takes the selected rows of the active pane, all folders, in the pane's order (by their index in `PrimaryFiles` or `SecondaryFiles`), calls `UnpackFoldersAsync`, and shows `UnpackText.Result` with `ShowMessage("Unpack", text, severity)`: `Warning` when `NotMoved > 0`, else `Informational`. The question is a `ContentDialog` shown through `DialogHost.ShowAsync`: `Title = UnpackText.Title(count)`, a wrapped `TextBlock` with `UnpackText.Question`, a `RadioButtons` with the three answers in the order of the enum (each item's text is `OptionLabel`, with `OptionExample` beside it when it is not empty), the first selected, `PrimaryButtonText = "Unpack"`, `CloseButtonText = "Cancel"`, `DefaultButton = Primary`. Anything but the primary button answers null.

- [ ] **Step 1: Write the failing tests.** In `ContextMenuBuilderTests`: replace the assertion that two folders disable `ctx-unpack` by: enabled with the label `Unpack 2 folders here` for `SelectionCount = 2, FolderSelectionCount = 2`; disabled for a folder and a file (`SelectionCount = 2, FolderSelectionCount = 1`); enabled as `Unpack folder here` for one folder; disabled for two folders with `SelectionInsideArchive`; enabled for one folder with it. In `UnpackFoldersShapeTests` (reading the app's source as `VideoSettingsShapeTests` does): the `ctx-unpack` case calls `UnpackSelectedFoldersAsync`; that method calls `UnpackFoldersAsync(`, orders by `IndexOf(`, shows `UnpackText.Result(` and uses `InfoBarSeverity.Warning`; the question uses `UnpackText.Title(`, `UnpackText.Question(`, `UnpackText.OptionLabel(`, `UnpackText.OptionExample(`, a `RadioButtons`, `DialogHost.ShowAsync(` and `SelectedIndex = 0`; `BuildContextMenuRequest` sets `SelectionInsideArchive`.
- [ ] **Step 2:** Run with filter `ContextMenuBuilderTests|UnpackFoldersShapeTests`. Expected: FAIL.
- [ ] **Step 3:** Implement the menu change, the request field, the window method and the dialog.
- [ ] **Step 4:** Run the two classes, the whole C# suite and the app type-check. Expected: PASS, the baselines.
- [ ] **Step 5:** Commit: `Unpack folder here takes several folders and asks about names that collide`.

### Task 5: Docs, checks, CI and the review

**Files:**
- Modify: `README.md` (the sentence about unpacking folders in place), `docs/CHANGELOG.md` and `docs/RELEASE_1.2.0.md` (under 1.2.0, with a manual case: select three folders that each hold a file of the same name, unpack, answer each way, undo), `docs/winui-migration/parity-gate.md` (rows `ops.unpack` and `ctx-pack`/`ctx-unpack`: the new method and tests), the spec ("What was built").

- [ ] **Step 1:** Write the docs from what was built.
- [ ] **Step 2:** Final checks: the whole C# suite, the app type-check, `npm run check`, `node --test scripts/tests/*.test.mjs`. Commit and push.
- [ ] **Step 3: User gate.** Ask the user to start CI on the pushed head and read the WinUI job (the C# tests on Windows, both UI smokes, the start-up budget).
- [ ] **Step 4:** Whole-branch review by a fresh reviewer, with this plan, the spec, the Review Focus and the rulings. Fix Critical and Important findings test-first in one pass; ledger the rest.
- [ ] **Step 5:** Report to the user: what is proven and where, every ruling, the deferred minors, and the manual check that remains (the dialog and the menu on a PC).
