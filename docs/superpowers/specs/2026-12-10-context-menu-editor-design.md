# Context menu editor

Date: 2026-12-10. Branch: `WorkingBranch`. Status: draft for the owner's approval.

One of three designs drawn up together on 2026-12-10, with [links](2026-12-10-links-design.md)
and [folder sync](2026-12-10-folder-sync-design.md). Order of the work across the three, agreed by
the owner: links stages 1 and 2, then this design's stages 1 and 2, then links stage 3 and 4, then
sync, then this design's stages 3 and 4.

A second reader went through this document as the one who would have to build it. The answers to
their questions are worked in; the ones the author decided alone are under
[Calls made in this design](#calls-made-in-this-design).

## What is wanted, and why

The owner wants to arrange SumaFile's right-click menus: choose which items appear, in what order
and under which submenus, and add commands of their own. They decided that Windows' own menu items
(those other programs add to Explorer's menu, such as 7-Zip or TortoiseGit) are included **as an
option**, off by default.

## How it works today

Read on 2026-12-10 at commit `af60ea4`.

* **Menus are built in code** by `ContextMenuBuilder.Build(ContextMenuRequest)` in
  `src-winui/SimpleFile.Core/ContextMenuBuilder.cs`, covered by
  `src-winui/SimpleFile.Tests/ContextMenuBuilderTests.cs`. It returns one of three menus:
  * **Recycle Bin**, when the folder shown is the Recycle Bin;
  * **a selection**, whose items are shown, hidden or greyed out by rules on the request (how
    many are selected, whether they are folders, files or archives, whether the other pane has a
    folder, the clipboard, and so on);
  * **empty space** (`BuildBackgroundMenu`), when nothing is selected.
* **Items** are `ContextMenuEntry` records with an ID such as `ctx-rename`, a label, a shortcut
  text, an icon and children. `CommandAliasCatalog` maps each ID to the app command it runs.
  Built-in submenus: Open with (filled with the apps for the file type), Send to (copy, move and
  compare to the other pane), Archive, Tools, New. The Details view adds a Columns submenu outside
  the builder (`MainWindow.Columns.cs`); it stays there and is not part of the layout.
* **Plugins** add groups (`PluginContextMenuGroup`, one per plugin) whose items carry a "when"
  condition.
* **The toolbar is already editable.** Its layout is the setting `commandSurface.layout`
  (`CommandSurfaceLayout`, version 1: `PrimaryToolbar` items of kind command or separator, and
  `OfferedPrimaryItems`, the plugin items offered once). The Settings page Toolbar edits it
  (`src-winui/SimpleFile.App/SettingsWindow.CommandSurface.cs`). This design follows that model.
* **The app's commands** are listed in `AppCommandCatalog` (85 routed commands, plus plugin
  commands); the command palette shows them.
* Windows' own menu items appear nowhere in SumaFile.

## Goals

1. For each menu, the user can reorder its items, hide them, group them into submenus of their
   own, and add any app or plugin command.
2. Reset each menu to the default; the default is exactly today's menu.
3. The layout is part of the whole-configuration export and import.
4. Commands of the user's own that run a program with the selection.
5. As an option, Windows' own menu items, in a place of the user's choosing.

## Not in this design

* The toolbar's overflow menu and the pane's More menu: they follow the toolbar.
* The menus of tabs, column headers and the preview pane.
* Renaming built-in items. Only submenus and the user's own commands have names the user gives.
* Keyboard shortcuts: they stay on the Shortcuts page; a menu item shows the shortcut it has.
* Commands of the user's own that run elevated.

## What must not happen

* Hiding an item in a menu makes its command unavailable elsewhere (palette, toolbar, shortcut).
* An item is enabled in a menu where its rule says it cannot run.
* A damaged or old layout leaves a menu empty or wrong: it falls back to the default for that
  menu.
* A command of the user's own runs through a command shell, or with arguments that a file name
  can break out of.
* A settings import brings in commands that run programs without the user seeing them first.
* A Windows extension that crashes or hangs takes SumaFile down, or delays the menu.

## Approaches considered

**Where the layout applies.**

* **The builder still builds every item with its rules; the layout only arranges (chosen).** The
  rules stay where they are tested, and the default layout reproduces today's menus exactly.
* Moving the rules into the layout: rejected; every layout would carry rules a user could break.

**Windows' own items.**

* **A helper process (chosen).** Shell extensions are third-party code; loaded into SumaFile, one
  that crashes or hangs takes the window with it. The media helper already shows the pattern:
  started on demand, ended when idle, a timeout on every request.
* Loading them in SumaFile's own process: rejected for that reason.

## The design

### Stage 1: the layout

* **Menus that can be arranged**, each with its own layout:
  1. **One file**
  2. **One folder**
  3. **Several items**
  4. **Empty space**
  5. **Recycle Bin**

  The builder picks the menu from the request as it does today; "a selection" becomes one of the
  first three by what is selected.
* **Storage.** `CommandSurfaceLayout` version 2 adds `ContextMenus`, a map from those five menu
  names to a list of entries, and `OfferedMenuItems`. An entry is one of:
  * `command`: a built-in menu item by its ID (`ctx-rename`), or an app command by its command ID;
  * `separator`;
  * `submenu`: a name and a list of entries;
  * `plugin-group`: a plugin's whole group, by plugin ID;
  * `plugin-command`: one plugin command, by its host command ID;
  * `custom`: one of the user's own commands, by its ID (Stage 3);
  * `windows-items`: where Windows' own items go (Stage 4).
* **Reading a layout** (`Normalize`): unknown IDs, duplicates and empty submenus are dropped;
  submenus nest at most three deep; a version 1 layout or a menu missing from the map gets the
  default. A layout that cannot be read is the default.
* **The default layout of each menu is today's menu**, generated from the builder's own output. A
  test builds every menu for a sweep of requests with and without the default layout and requires
  the same result.
* **Built-in submenus** become ordinary submenus in the default layout (Send to, Archive, Tools,
  New), so the user can change them. Open with stays one item whose children are the apps found.
* **New items.** A built-in item or plugin group not in a saved layout is added once at its
  default place and noted in `OfferedMenuItems`, as new toolbar items are. Removed after that, it
  stays removed.
* **Applying it.** `ContextMenuBuilder.Build(request, layout)` builds every item with its rules,
  then lays them out: an item hidden by its rule is not shown, greyed out stays greyed out, and an
  empty submenu or a separator next to another or at an end is not shown.
* **Where an item may appear.** Each built-in item declares which of the five menus it can appear
  in. A test checks the declaration against the builder's rules on sample requests, so the editor
  never offers an item where it could never show.

### Stage 2: the Context menus page in Settings

* A new page beside Toolbar and Shortcuts, saved with Save as the others are.
* **A menu picker** (the five menus) and **a tree** of its entries, edited by drag and drop and by
  keyboard: move up, move down, into the submenu above, out of a submenu.
* **Buttons:** Add command (a searchable list of the built-in items that can appear in this menu,
  the app's commands, plugin commands and groups, and the user's own commands), Add separator,
  Add submenu, Rename (submenus and own commands), Remove, Reset this menu.
* **A preview** of the menu as it would show, for a sample: "a .txt file", "a folder", "three
  items", "empty space", "the Recycle Bin".
* **App commands in menus.** The palette has no rules of when a command applies, so an app command
  could not be greyed out where it cannot run. Each app command therefore declares whether it acts
  on the selection. One that does (rename, delete, restore, copy path…) is offered only through its
  built-in menu item, which carries the rules. One that does not (open a window, go to a folder,
  toggle the second pane…) can be added to any menu and is always enabled.
* The page is covered by the dialog visibility check in the UI smoke.

### Stage 3: commands of the user's own

* **Stored** in the setting `contextMenu.customCommands`: a list of commands, each with an ID,
  a name, a program, an argument line, a working folder, what it is for (files, folders, both,
  empty space) and optional file extensions.
* **The program must be an `.exe`.** Programs that read a whole command line as commands are
  refused, because a file name could carry commands to them: `cmd.exe`, `command.com`,
  `wscript.exe`, `cscript.exe`, `mshta.exe`, `wsl.exe`, `bash.exe`, `sh.exe`. Batch files are
  refused for the same reason (Windows runs them through `cmd.exe`).
* **PowerShell** (`powershell.exe`, `pwsh.exe`) is allowed only as `-File <script>` followed by the
  script's arguments, with no placeholder before the script; `-Command`, `-c` and
  `-EncodedCommand` are refused. Arguments after the script reach it as plain values.
* **Placeholders** in the argument line and the working folder: `{path}` (the first selected
  item), `{paths}` (each selected item as an argument of its own), `{folder}` (the folder shown),
  `{name}`, `{stem}` (the name without its extension), `{ext}`.
* **Running it:** the argument line is split into arguments by Windows' own rules, each
  placeholder is put into its argument as plain text, and the program is started with the
  argument list (`ProcessStartInfo.ArgumentList`, `UseShellExecute = false`). No command shell is
  involved, so a file name cannot add a command.
* **Editing** is on the Context menus page: a list of the commands and a form for one, with a
  "Try it" button on the current selection.
* **They are app commands too**, registered in `AppCommandCatalog` as `custom:<ID>` with an ID that
  never changes: they appear in the command palette, can get keys on the Shortcuts page and can be
  put on the toolbar.
* **Items that are not files on a drive** (entries inside an archive, Recycle Bin items) have no
  path a program could open: there the user's own commands are greyed out, with the reason in the
  tooltip.
* **A settings import** that adds or changes commands of this kind lists them, program and
  arguments, and asks before keeping them. Declined, the rest of the import is kept without them.

### Stage 4: Windows' own items (an option)

* **A setting**, "Show Windows' own menu items", off by default, on the Context menus page.
* **Which menus:** One file, One folder, Several items, and Empty space (the folder's own
  background menu: New, Open in Terminal and the like). Not the Recycle Bin, whose items SumaFile
  lists as the files Windows keeps them in. Greyed out, with the reason, for entries inside an
  archive.
* **Where:** the `windows-items` entry is always the only entry of a submenu of its own; the editor
  does not let it sit directly in a menu or beside other entries, because its items arrive after
  the menu has opened. By default that submenu is "More options" at the end of each menu, as
  Windows 11 does; it is an ordinary submenu that can be renamed or moved.
* **The helper.** A new program, `sumafile-shell-menu.exe`, started on demand and ended when idle,
  as the media helper is (`crates/sumafile-media-client` shows the pattern). It runs a
  single-threaded COM apartment. For a request with the selected paths it gets the shell's menu
  for them (`IShellFolder::GetUIObjectOf` for `IContextMenu`; for empty space, the folder's
  background menu through `IShellFolder::CreateViewObject`), fills a hidden menu with
  `QueryContextMenu`, lets owner-drawn submenus fill themselves (`IContextMenu2`/`3` and
  `WM_INITMENUPOPUP`), and answers with the items: ID, text, verb, greyed out or not, children, and
  icon as PNG bytes. Asked to run an item, it calls `InvokeCommand` with SumaFile's window handle,
  so what the item shows belongs to SumaFile's window.
* **Items SumaFile has itself** (by verb: open, cut, copy, paste, delete, rename, properties,
  link) are left out.
* **The menu never waits for the helper.** It opens with SumaFile's items at once. The helper is
  asked as the menu opens; its submenu shows "Loading…" until the answer comes, within one second,
  or says "Windows items did not answer". A helper that crashes is started again for the next
  menu.
* **The 50 ms startup budget** is untouched: nothing of this runs before the first menu that
  shows Windows items.

## Tests

* Core: layout reading, including damaged and old layouts and a sweep of made-up layouts as the
  settings reader has; the default equal to today's menus; applying a layout to every kind of
  request; the declarations of where each item may appear.
* Own commands: splitting the argument line and filling the placeholders, with names that hold
  quotes, spaces, `&`, `|`, `%` and `^`; batch files refused; the import asking.
* The shell helper: its protocol against a fake; on Windows CI, the menu of a file in a temporary
  folder holds the "open" verb and is left out as one SumaFile has.
* The UI smoke: each menu opened after a saved custom layout; the Context menus page, with the
  visibility check.

## What is left to the builder

The page's exact look, the tree control, icons of submenus, the preview's look, and the helper's
message format.

## Calls made in this design

Decided by the author, not by the owner:

* Five menus, each with its own layout; the menus of tabs, headers and the preview are not
  covered.
* The rules of each item stay in the builder; the layout arranges only.
* Built-in items cannot be renamed.
* Own commands start only `.exe` programs, without a command shell; batch files are refused.
* Windows' own items go in a "More options" submenu by default, and run in a helper process with a
  one-second limit. They are only ever the sole entry of a submenu, and are offered in four menus,
  not the Recycle Bin.
* App commands that act on the selection are offered only through their built-in menu items;
  the others are always enabled. No new rules are written for the palette.
* Command interpreters are refused as the program of an own command, except PowerShell with
  `-File`.
* Own commands are app commands as well (palette, shortcuts, toolbar).
* Own commands and Windows items are greyed out for items inside archives and the Recycle Bin.
