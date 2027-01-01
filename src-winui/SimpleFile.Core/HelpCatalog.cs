namespace SimpleFile.Core;

/// <summary>Only reviewed, built-in commands can be opened from a guide. A search never runs one.</summary>
public sealed record HelpTopic(string Title, string Command, string Keywords, string Introduction, params string[] Steps);

public sealed record HelpResult(HelpTopic Topic, AppCommand Action)
{
    public string Title => Topic.Title;
}

internal sealed class HelpCatalog
{
    private static readonly HelpTopic[] Guides =
    [
        new("Work in two folders", "home-dashboard", "navigate side by side split dual pane compare links",
            "Keep a working folder and an archive in view. Save the layout to reopen it from Home.",
            "Open the first folder, then choose Open or close second pane. Use the path bar to choose the other folder.",
            "Choose Link or unlink panes to follow matching subfolders. If one side has no matching folder it stays in place.",
            "The + and ≠ markers use listing details. Use Sync folders with Contents (SHA-256) to check file contents.",
            "Open Home and choose Save current under Workspaces."),
        new("Return to an open project", "find-tab", "color lock pin tabs path sibling",
            "Name tabs after your projects. Search both panes without opening the same folder twice.",
            "Right-click the tab and choose Customize tab. Give it a name, color or both.",
            "Lock the folder if browsing away should open a separate tab. Pin a tab to protect it from closing.",
            "Use Find open tab and type part of the path, name or color. Choose a result to focus it.",
            "Use a path bar arrow to filter sibling folders. Press Ctrl+Enter for a new tab or Shift+Enter for the other pane."),
        new("Filter a folder", "filter", "masks wildcard extension size hide exclude saved filter library",
            "Narrow the current folder as you type. Each pane keeps its own filter.",
            "Type part of a name or use a mask like *.jpg. A question mark matches one character.",
            "Try *.jpg;*.png;!draft*;size:>=2MiB for images at least 2 MiB in size. Use kind:folder for folders.",
            "Press Ctrl+Enter in Filter mode. Enter a name, choose Add, then Save and apply.",
            "From the command palette, type the saved name to apply it in another folder. Press Escape to clear the filter."),
        new("Find text inside files", "find-files", "content search regex wildcard log line exclude mask filter",
            "Search under the active folder. Combine filename and content rules to narrow the results.",
            "In Find files, choose Wildcards and enter *.log; *.txt for the names. Exclude build/ to skip folders named build.",
            "Enter words in Text inside the file or enable Regular expression. Choose Find.",
            "For larger logs, choose Search line by line up to 256 MiB per file. Check the coverage summary for skipped files.",
            "Choose View match to inspect the file. If it changed, repeat the search before relying on the result."),
        new("Search across drives", "search-everywhere", "index filename catalog windows search exclusions fast",
            "Add folders to a local name index to find files without visiting every folder on each search.",
            "Choose Indexed locations and add the folder you want to search. Review any excluded paths.",
            "Let the scan finish. Live updates are optional. Refresh after a drive has been disconnected.",
            "Search by name, extension or date. A result can refer to a file that moved after the last update."),
        new("Read a large log", "view-file", "hex binary bytes tail viewer offset line follow end text",
            "Select a file in the active pane. The read-only viewer loads a block at a time.",
            "Enter L5000 for a line, 0x1000 for a byte offset or 75% for a position in the file.",
            "Find text or switch to hex to search for exact bytes. Inspect the highlighted match and its offset.",
            "Turn on Follow end to keep up with a growing log. Turn it off to read an earlier section."),
        new("Compare two files", "compare-files", "diff side by side edits text hex binary changes",
            "Select two files together or one file in each pane.",
            "Open the side-by-side comparison. Choose Changes only to hide matching lines.",
            "Search both files with Ctrl+F. Use F7 or Shift+F7 to visit each change. Choose a row to read its full text.",
            "For large or binary files the comparison samples differing bytes. Use SHA-256 checksums to verify a complete file."),
        new("Review a folder sync", "sync-folders", "compare backup mirror conflict restore SHA-256 two-way sync results report",
            "Check both paths carefully. A mirror can remove extra files from the destination.",
            "Select the two folders and direction. Use Contents (SHA-256) to detect changes even when sizes and dates match. This reads file data.",
            "Choose Preview. Check exclusions, blocked items and proposed deletions. Use Compare to inspect a conflict before choosing a version.",
            "Keep both copies if you need them. Export writes a JSON record of the preview. Save it outside both folders.",
            "After the run, choose Transfers, Details and Review results. Open Operation history to find retained versions."),
        new("Copy to several folders", "transfer-to", "backup distribute batch move destination lists space folders",
            "Select files in the active pane. Send them to as many as 16 destinations, each with its own job and Undo step.",
            "Find a tab, recent folder or bookmark. You can also browse or add a full path. A move takes a single destination.",
            "Choose Saved lists and Save current to reuse these folders. Review the paths before adding a saved list.",
            "Check space combines estimates on the same volume. Review any warning about metadata before starting.",
            "Watch each job in Transfers. If a folder was replaced, verify the drive and select that folder again."),
        new("Recover an interrupted copy", "unfinished-transfers", "resume restart transfer queue failed pause partial retry results report",
            "A paused or interrupted transfer can keep partial data for the next attempt.",
            "Reconnect the original drive or share. Keep any .sumafile-partial and state files in place.",
            "Open Unfinished transfers. Check the source, destination and conflict choices for the job.",
            "Resume one job. In Transfers, open Details and Review results. Search by path or error and check each pass.",
            "Only remove kept data after you are sure you no longer need it to complete the operation."),
        new("Select files by rule", "select-by-rule", "expression masks filter wildcard size invert selection",
            "Build a selection across the current view, including files outside the visible rows.",
            "Choose Flat view including subfolders first if you want to work across a tree.",
            "Include *.jpg; *.png and exclude draft* to select two image types except drafts.",
            "Try !isFolder && size > 1MiB in the condition field. Preview the count before applying.",
            "Open Save or manage rules and choose Save as new. Find it by name in the command palette."),
        new("Organize photos and notes", "find-annotations", "rating stars catalog label tags batch collection",
            "Ratings, notes and labels live in your profile and leave the file contents alone.",
            "Choose Manage labels and create a label such as Ready for print.",
            "Select files and choose Edit labels. Use Edit rating and note to apply a rating across the selection.",
            "Open Ratings and labels from Home. Search the saved records even when a drive is disconnected.",
            "Reveal a match, save the results as a collection or export the records. Paths can become outdated."),
        new("Build a custom view", "display-rules", "formula calculated column highlight color labels size",
            "Give the active pane a column or visual rule for the files you work with.",
            "Open Columns and highlights and add a calculated column. Try round(bytes / 1MiB, 2) for a size in MiB.",
            "Add a highlight with a condition such as !isFolder && size > 1GiB. Review the examples before applying.",
            "For a label you created, try hasLabel('Ready for print'). Include the Labels column to see assignments."),
        new("Rename a batch", "advanced-rename", "number files template pattern regex sequence preset",
            "Start with a selection. The preview shows the new names before anything is renamed.",
            "Set the order first. Use a template such as {=pad(index,3)}-{stem}{suffix} to prefix a number.",
            "Set a condition if only some items should change. Inspect skipped items and resolve collisions.",
            "Review the full preview before applying the changes. Save the settings as a preset to reuse them."),
        new("Repeat a workflow", "workflows", "automate command script copy move button toolbar import trigger",
            "Combine several operations with conditions. Try a small selection of disposable files first.",
            "Start a workflow that uses the selection. Add a Copy step to Sorted\\{ext} with the condition size > 0 && !isFolder.",
            "Preview the proposed paths and arguments. Check the order of steps and any conflicts.",
            "Review executable names and arguments in imported workflows before running them. Find saved workflows under Tools."),
        new("Send a file in parts", "file-parts", "split join verify SHA-256 manifest checksum combine numbered",
            "Divide a file for transport, then verify it before joining the parts.",
            "Select a file, choose a part size and split into a new folder. Keep the numbered files and .sfparts.json together.",
            "Select the manifest or one part at the destination. Use Check parts before joining.",
            "Choose Join parts with a new filename. Check the completed hash against the original.",
            "For plain numbered parts, obtain the part count or a trusted digest. A missing last part can otherwise go unnoticed."),
        new("Export a file list", "export-file-list", "CSV TSV table copy report spreadsheet inventory JSON HTML",
            "Save an inventory of a selection or the entire filtered view.",
            "Filter the folder or select files. In Export file list, choose which rows to include.",
            "Pick and order columns. Some on-demand details may be blank. Preview the results.",
            "Save as CSV, TSV, JSON or HTML, or use Copy table for tab-separated text. Review paths before sharing."),
        new("Check an archive", "view-archive", "zip 7z tar rar inspect extract compressed",
            "Select an archive and inspect its entries before extracting it.",
            "Check the number of entries and expanded sizes. Look for names Windows cannot use.",
            "Review skipped entries and proposed name changes. Choose a fresh extraction folder.",
            "Inspect the extracted files before opening them. Keep the original archive until you have checked the result."),
        new("Find disk usage", "space-map", "large files disk free space storage cleanup",
            "Explore the space used under a folder before deciding what to keep.",
            "Open the folder you want to measure. Choose Disk space map.",
            "Select a large folder to see what it contains. Check the list for individual files.",
            "Reveal a file in its folder before moving it. Use Duplicate checker for a separate review of possible duplicates."),
        new("Review duplicate copies", "duplicate-checker", "identical duplicates cleanup recycle hard links streams attachments",
            "Scan by content so files with the same name and different contents stay separate.",
            "Choose the folders to compare. Protect folders that should always keep their copies.",
            "Review each group. Check the copies you want to remove and leave at least one unchecked.",
            "Prefer the Recycle Bin. Hard links share edits and permissions. Replacement and permanent deletion cannot be undone.",
            "If a copy has different attached data, review it separately. Cancel stops further work and keeps completed results."),
        new("Review disk cleanup", "disk-cleanup", "large files duplicates recheck reclaim space",
            "Locate large files and identical copies in the current folder and its subfolders.",
            "Choose a size in MiB and select Analyze. The threshold applies to large files.",
            "Reveal a row in its folder to inspect it. Recycle a file only when you are sure you no longer need it.",
            "A changed file can block removal. Run the scan again to review the current files."),
        new("Customize SumaFile", "settings", "settings preferences keyboard shortcuts import export diagnostic report logs",
            "Use Settings to change the workspace or prepare a local report.",
            "Open Shortcuts to change key assignments. Resolve conflicts and save. Help shows the saved bindings.",
            "Use Toolbar to choose button labels for Second pane and View. Open View → Profiles to save a workspace layout.",
            "Open Backup & reset to import settings. Use Details to compare each change. Undo last import lets you keep later edits.",
            "For a problem, open Diagnostics and choose Save diagnostic report. Logs are optional. Review the text before saving."),
    ];

    private readonly HelpResult[] _topics;
    private readonly KeyboardShortcutAssignment[] _keys;

    internal HelpCatalog(IDictionary<string, List<string>>? overrides, IEnumerable<Workflow>? activeWorkflows = null)
    {
        var actions = AppCommandCatalog.WithEffectiveShortcuts(
            Guides.Select(topic => AppCommandCatalog.Find(topic.Command)!), overrides);
        _topics = Guides.Zip(actions, (topic, action) => new HelpResult(topic, action)).ToArray();
        _keys = KeyboardShortcutMap.EffectiveShortcuts(overrides).Concat(Workflow.ShortcutEntries(activeWorkflows ?? []))
            .OrderBy(binding => binding.Group, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(binding => binding.Label, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    private static string[] Words(string query) =>
        query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    public HelpResult[] Topics(string query)
    {
        var words = Words(query);
        return _topics.Where(row => words.All(word =>
                row.Title.Contains(word, IgnoreCase) || row.Topic.Keywords.Contains(word, IgnoreCase) ||
                row.Action.Label.Contains(word, IgnoreCase) || row.Action.Shortcut?.Contains(word, IgnoreCase) == true ||
                row.Topic.Introduction.Contains(word, IgnoreCase) || row.Topic.Steps.Any(step => step.Contains(word, IgnoreCase))))
            .OrderByDescending(row => words.Count(word => row.Title.Contains(word, IgnoreCase)))
            .ToArray();
    }

    public KeyboardShortcutAssignment[] Shortcuts(string query, bool modifiedOnly = false)
    {
        var filter = new ShortcutQuery(query);
        return _keys.Where(binding => (!modifiedOnly || binding.IsModified)
            && filter.Matches(binding.Definition, binding.Shortcuts)).ToArray();
    }
}
