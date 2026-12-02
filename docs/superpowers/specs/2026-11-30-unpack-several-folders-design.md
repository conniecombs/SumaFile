# Unpack several folders at once: design

Status: approved and built; see "What was built" at the end.

## What is wanted, and why

**Unpack folder here** (right-click, Archive) moves what is directly inside a folder up one level and removes the
folder. It is offered for one selected folder only. The user wants it for several selected folders at once, as one
action with one Undo, and wants to be asked what to do when names collide, because across folders they often do:
ten albums that each hold `cover.jpg` would end as `cover (1).jpg` to `cover (9).jpg`, with nothing to say which
album each came from.

## How it works today

`WorkspaceFileOpsController.UnpackFolderAsync` lists the folder, moves its entries to the parent with the
"keep both" answer (a taken name becomes `name (1).ext`), removes the folder only when it is then empty, and pushes
one Undo entry ("Flatten folder") that makes the folder again and moves the entries back. `ContextMenuBuilder`
enables `ctx-unpack` only for a selection of exactly one folder, and `MainWindow.UnpackSelectedFolderAsync` runs it
for the active row. The move itself is the file service's ordinary move.

## Goals

1. The command is offered when every selected item is a folder, for any number of them.
2. All selected folders are unpacked as one action: one Undo step puts every item back into the folder it came
   from, under the name it had.
3. Before anything moves, SumaFile finds the names that would collide and, when there are any, asks once what to
   do with them.
4. A folder that cannot be emptied stays, with what is left in it, and the message says which.

## Non-goals

- Unpacking more than one level deep: only what is directly inside a selected folder moves, as today.
- A place for the command other than the right-click menu (no shortcut, no palette entry, no toolbar button).
- A list of every rename to review before it happens. The question gives one example and a count.
- A mixed selection. With a file among the selected items the command stays disabled.

## Anti-goals

- An item that ends up under a name nobody can trace back, without the user having chosen that.
- A folder deleted while something is still in it.
- An Undo that leaves items outside the folder they came from, or under the name the unpack gave them.

## Approaches

- **A. Repeat today's unpack for each folder.** The smallest change, and each folder is its own Undo step:
  undoing five folders takes Ctrl+Z five times. Collisions are numbered silently.
- **B. One action for all selected folders.** One move, one Undo, one message. Collisions numbered silently.
- **C. B, and a question when names collide.** Asked once, before anything moves.

The user chose **B and C**.

## The design

### When the command is offered

Every selected item is a folder. With one folder the menu says **Unpack folder here**, as today; with several,
**Unpack 5 folders here**. It stays in the Archive submenu of the right-click menu.

### What counts as a collision

Names are compared as Windows compares them (without regard to case). An item directly inside a selected folder
collides when its name is

- the name of an item directly inside another selected folder;
- the name of something already beside the selected folders; or
- the name of one of the selected folders themselves (`Album\Album`, or `A\B` while `B` is selected too): that
  name is still taken at the moment the item moves.

### The question

Shown only when at least one name collides, before anything is moved. Cancel leaves everything as it was.

```
┌ Unpack 5 folders ─────────────────────────────────────────────┐
│ 12 items have names that are already taken, for example        │
│ cover.jpg (in Album 1, Album 2 and Album 3).                   │
│                                                                │
│ (•) Put the folder's name in front     Album 3 - cover.jpg     │
│ ( ) Keep both, numbered                cover (1).jpg           │
│ ( ) Leave them in their folders                                │
│                                                                │
│                                        [ Unpack ]  [ Cancel ]  │
└────────────────────────────────────────────────────────────────┘
```

- **Put the folder's name in front.** Every item whose name collides becomes `<folder> - <name>`, files and
  folders alike. All the items of one collision get it, so none of them keeps the plain name by the accident of
  coming first. An item that collides with something already beside the folders gets it too; what was already
  there is not touched. A name that is taken even with the folder's name in front, or that would be too long, is
  numbered instead.
- **Keep both, numbered.** As today: `cover (1).jpg`, `cover (2).jpg`, in the order the folders are listed in
  the pane.
- **Leave them in their folders.** No item of a collision moves. Their folders are then not empty and stay.

Items whose names do not collide move under their own names whatever the answer.

The same question is asked for a single folder when a name collides. Today that case is numbered without asking.

### The action

One move for all the items, to the names worked out above, through the file service's move of exact
source-and-destination pairs. Then each selected folder that is empty is removed; one that is not stays. An item
that cannot be moved (a file another program holds, say) stays in its folder and does not stop the others.

The message afterwards says what happened when it is not simply "everything was unpacked": which folders stay
and why (items left because their names were taken, or items that could not be moved).

### Undo and Redo

One Undo step, named for what was done ("Unpack folder", "Unpack 5 folders"). Undo makes again the folders that
were removed and moves each item back into its folder under its original name. Redo repeats the same moves to
the same names. As with every Undo here, an item that is no longer where the unpack put it counts as undone.

## Calls I made (for the user to correct)

- The command is offered only when every selected item is a folder. The user did not answer this; it was my
  recommendation.
- "Put the folder's name in front" is the choice that is selected when the question opens. It is the answer the
  question exists for; pressing Enter then does not do what an unpack did before this change.
- A single folder with a colliding name is asked the same question, where today it is numbered silently.
- The separator is ` - ` (`Album 3 - cover.jpg`).
- With "Leave them in their folders", every item of a collision stays, not all but the first.
- The Undo entry is called "Unpack folder" instead of today's "Flatten folder", to match the menu.

## Left to the builder

- Whether a folder inside an archive can take the new path (the move of exact pairs inside an archive). If not,
  several folders are offered on disk only, and one folder inside an archive is unpacked as today.
- The shape of the code: a planner in `SimpleFile.Core` that takes the listed folders and the names beside them
  and returns the moves and the collisions (pure, tested without a disk), the controller method, the dialog.
- Wording of the result message.

## Verification

Tests of the planner (each kind of collision, each answer, case, long names, the order), of the controller
against the test file service (one Undo that restores names and folders; a folder that stays), and of the menu
(the test that pins "disabled for two folders" changes). The dialog is WinUI and is checked by reading its
source, as the other dialogs are; the manual check is to unpack a few album folders on a PC.

## What was built

The design as written, in five tasks (`docs/superpowers/plans/2026-11-30-unpack-several-folders.md`). Where this
section differs from the text above, this section is right.

- **The planner** (`SimpleFile.Core/UnpackPlanner.cs`) works out the collisions and, for each answer, the exact
  name of every item. Names that are kept are reserved before any name is made up, so a made-up name never
  equals one of them. A name that would be longer than 255 characters is numbered instead, and an item for which
  nothing fits stays in its folder.
- **The action** (`WorkspaceFileOpsController.UnpackFoldersAsync`) lists the folders and what is beside them,
  asks when names collide, and moves everything in one request through the file service's move of exact pairs,
  which never replaces what is there. A move that fails for some items, or is stopped, still gives one Undo step
  for what moved; what a stopped move never reached is not counted as "could not be moved". Until this work a
  failed or stopped unpack left no Undo step at all.
- **Every move is "create-only"**, the first one, Undo and Redo: a path that is taken is never replaced, merged
  into, or taken for the item (the file service would merge a folder into one that is there, and finish a file
  whose bytes are there by deleting its source, for any other action). An item whose name was taken meanwhile
  stays where it is and is counted.
- **Undo** makes again the folders that were removed, or uses one that is there again, and moves back each item
  that is still where the unpack put it. **Redo** repeats the recorded moves; it no longer lists the folder
  again, so what was put into a folder after the Undo stays there. The step records, item by item, which side
  each item is on, and an Undo or a Redo is all or nothing: when one item fails, the items that moved in that
  run are moved back (and a folder made for them goes again), so the step stays on its side of the stack with
  nothing changed. An item counts as gone only when the file system says it is missing; one whose check failed
  is moved, or fails, with the rest. What was gone is said in the status line.
- **A folder that is a link** (a junction, a symbolic link) is removed only when the folder it points to is
  empty (`EmptyFolder.Remove`), for every caller: removing a link does not need the folder to be empty.
- **Folders in different places** (search results) are not offered, and are refused with a message if asked.
- **Hidden items** (the Hidden or System attribute) collide and move like the others; the question says how
  many of the colliding items are hidden, and gives a visible one as its example when there is one.
- **When the file service stops answering** in the middle of a move, what moved is found on disk (at its new
  place and no longer at its old one) and is in the Undo step; the message gives the service's words. The
  checks Undo and Redo make of each item run off the window's thread.
- **The UI smoke** (`unpack-folders`) shows the window's own question, checks its answers and their names for a
  screen reader, presses Unpack, and unpacks, undoes and redoes two folders through the real file service.
- **Inside an archive** nothing is on disk and the move of exact pairs does not apply: one folder is unpacked as
  before, without the question, and the menu does not offer several.
- **The window** passes the folders in the pane's order, shows the question on its own thread, and says in the
  message bar what stayed: how many items were unpacked, how many were left and why, and which folders are
  still there (or could not be removed, when no item stayed). Nothing is said when everything was unpacked, or
  when the unpack was stopped before it changed anything. For a single folder the message does not name the
  folder again. Each answer of the question is a radio button with a name a screen reader reads (its words
  and its example), and the group is named by the question; that has not been heard on Windows yet.

## Decisions made while building

These were decided during the build and the review without asking; each can
be overruled. CI passed on the result (run 46345396273, commit `f79370f`).

- **Undo and Redo are all or nothing.** When a step of an Undo or Redo fails,
  what the run moved is moved back and the step stays where it was. Otherwise
  the items that had already moved could not be undone with Ctrl+Z. If the
  rollback itself fails, the step's record stays true per item but the step
  is on its old side; this should be rare.
- **A folder that moved only in part** (its rename was refused and the
  service copied what it could) is undone only once the leftover in its
  original place has been dealt with by hand. Until then Undo changes nothing
  and says so. Merging back would need an undo file by file.
- **Hidden items still collide and move**, since a folder cannot be removed
  while they are in it. The question counts them ("3 of them hidden") and
  shows a visible item as its example when there is one.
- **Nothing is said after a Cancel that changed nothing.** A cancelled
  question, or a move stopped before its first item, shows no message.
- **Items the user stopped are not "could not be moved".** After a stop, only
  items the service refused are counted as not moved.
- **For one folder, the folder is not named again** in the result: "The
  folder is still there." says it.
- **Items no name fits** are reported with "because their names are taken":
  their own name is taken, and the longer names would not fit.
- **The example beside an answer is cut at 280 pixels** with an ellipsis; the
  whole name is in the tooltip. A name can be 255 characters long.
- **With nothing selected the menu has no unpack entry at all**; it is the
  menu of the pane's empty part.
- **The Undo step of the one-folder unpack inside an archive** is named
  "Unpack folder" like the others.
- The question is shown from the window's thread, because the unpack lists
  the folders off it. The numbering of "Keep both" is the transfer conflict
  prompt's own rule, so both number alike.
- The review ran before the CI run was asked for, so that one run on the
  final commit was enough.

Not checked on a PC: the dialog read by Narrator, and manual case 16 of the
1.2.0 release notes.
