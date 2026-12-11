using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// What a comparison says: its row in the Transfers window while it reads, and the dialog with what it found.
/// The file service compared (<c>compare_with_progress</c>); this puts the result into words.
/// </summary>
public static class TransferComparisonText
{
    public const string CopyMissing = "Copy missing files";
    public const string CopyMissingAndDifferent = "Copy missing and different files";
    public const string Close = "Close";

    /// <summary>The answer for files that are there, for a copy of what is missing: they are left.</summary>
    public const string ActionForMissing = TransferConflictActions.Skip;

    /// <summary>The answer for a copy of what is missing or different: the rule that replaces a different file.</summary>
    public const string ActionForMissingAndDifferent = TransferConflictActions.ReplaceDifferent;

    /// <summary>The rule the classes go by, whatever the check mode: nothing is read to compare.</summary>
    public const string Rule =
        "Files count as the same by size and time: the same size, and modification times no more than two seconds apart.";

    /// <summary>
    /// One row of the dialog's table. <paramref name="More"/> counts what <paramref name="Examples"/> leaves
    /// out, when it does not name every one.
    /// </summary>
    public sealed record Row(string Label, string Count, string Size, IReadOnlyList<string> Examples, string? More = null);

    public static string RowTitle(int items, string destination) =>
        $"Comparing {items} {(items == 1 ? "item" : "items")} with {PathRules.Basename(destination)}";

    public static string DialogTitle(string destination) => $"Compared with {PathRules.Basename(destination)}";

    /// <summary>What the row says while the comparison reads. How much there is in all is not known in advance.</summary>
    public static string Reading(ProgressUpdate update) => update.CurrentFiles == 0
        ? "Reading folders…"
        : $"{Files(update.CurrentFiles)} read · {TransferProgressFormatter.FormatBytes(update.Current)}";

    /// <summary>What was read at the source, as the dialog's first line.</summary>
    public static string Read(TransferComparison result)
    {
        var verb = result.Files == 1 ? "was" : "were";
        return result.Folders == 0
            ? $"{Files(result.Files)} {verb} read at the source."
            : $"{Files(result.Files)} in {Folders(result.Folders)} {verb} read at the source.";
    }

    /// <summary>
    /// One row for each class, in a fixed order, also for a class with nothing in it: a row that is missing
    /// would leave open whether the class was looked for.
    /// </summary>
    public static IReadOnlyList<Row> Rows(ComparisonCounts counts)
    {
        Row Of(string label, ComparisonClass found, string noun = "file") => new(
            label,
            found.Files == 0 ? "None" : Counted(found.Files, noun),
            found.Files == 0 || found.Bytes == 0 ? "" : TransferProgressFormatter.FormatBytes(found.Bytes),
            found.Examples,
            More(found));

        var only = (counts.OnlyThere.Files, counts.FoldersOnlyThere) switch
        {
            (0, 0) => "None",
            (var files, 0) => Files(files),
            (0, var folders) => Folders(folders),
            var (files, folders) => $"{Files(files)} and {Folders(folders)}",
        };
        // A folder that is not there counts with the files that are not: a copy would make it, empty or not.
        var missing = (counts.Missing.Files, counts.MissingFolders) switch
        {
            (_, 0) => Of("Missing at the destination", counts.Missing),
            (0, var folders) => Of("Missing at the destination", counts.Missing) with { Count = Folders(folders) },
            var (files, folders) => Of("Missing at the destination", counts.Missing)
                with { Count = $"{Files(files)} and {Folders(folders)}" },
        };
        return
        [
            missing,
            Of("Different size", counts.DifferentSize),
            Of("Same size, other time", counts.OtherTime),
            Of("The same", counts.Same),
            // A folder where the source has a file, or a file where it has a folder: neither is a file.
            Of("In the way", counts.InTheWay, "item"),
            new(
                "Only at the destination",
                only,
                counts.OnlyThere.Bytes == 0 ? "" : TransferProgressFormatter.FormatBytes(counts.OnlyThere.Bytes),
                counts.OnlyThere.Examples,
                More(counts.OnlyThere)),
            new(
                "Could not be read",
                counts.Unreadable.Folders == 0 ? "None" : Folders(counts.Unreadable.Folders),
                "",
                counts.Unreadable.First is { Length: > 0 } first ? [first] : [],
                counts.Unreadable is { Folders: > 1, First.Length: > 0 } ? $"and {counts.Unreadable.Folders - 1:N0} more" : null),
        ];
    }

    /// <summary>How many of a class the examples leave out, when they do not name them all.</summary>
    public static string? More(ComparisonClass found) => found.Files > (ulong)found.Examples.Length
        ? $"and {found.Files - (ulong)found.Examples.Length:N0} more"
        : null;

    /// <summary>
    /// When most of what a copy would do is files of the same size and another time: such files are usually the
    /// same, at a destination that does not keep a file's time, and there is a setting for that.
    /// </summary>
    public static string? TimesNote(ComparisonCounts total)
    {
        var differs = total.Missing.Files + total.DifferentSize.Files + total.OtherTime.Files;
        if (total.OtherTime.Files == 0 || total.OtherTime.Files * 2 <= differs)
        {
            return null;
        }

        return $"{Files(total.OtherTime.Files)} have the same size and another time, which is most of what differs. "
            + "Where the destination does not keep a file's time, such files are usually the same. To have a copy "
            + "leave them, set \"Decide a file is already up to date by\" to Size only in Transfer defaults.";
    }

    /// <summary>The width of the dialog's content when its buttons fit in a dialog of the usual width.</summary>
    public const double UsualContentWidth = 440;

    /// <summary>
    /// The width three buttons need: each 232, which holds <see cref="CopyMissingAndDifferent"/>, and the two
    /// gaps of 8 between them.
    /// </summary>
    public const double ContentWidthForThreeButtons = 712;

    /// <summary>What is not content between the two edges of the window: the dialog's padding and a margin.</summary>
    private const double AroundTheContent = 96;

    /// <summary>
    /// How wide the dialog's content is at least. The buttons of a dialog share its width in equal parts. With
    /// both copy buttons and Close there are three, and a third of the usual dialog cuts the longest label
    /// off: the dialog is then as wide as three such buttons need, where a window
    /// <paramref name="windowWidth"/> wide has the room.
    /// </summary>
    public static double ContentWidth(bool twoCopyButtons, double windowWidth) =>
        twoCopyButtons && double.IsFinite(windowWidth)
            ? Math.Clamp(windowWidth - AroundTheContent, UsualContentWidth, ContentWidthForThreeButtons)
            : UsualContentWidth;

    public static bool CanCopyMissing(ComparisonCounts total) => total.Missing.Files > 0 || total.MissingFolders > 0;

    public static bool CanCopyDifferent(ComparisonCounts total) =>
        CanCopyMissing(total) || total.DifferentSize.Files + total.OtherTime.Files > 0;

    /// <summary>
    /// What the dialog says when a copy would find nothing to do. Not when a folder could not be read, or
    /// something is in the way: what lies there is not known.
    /// </summary>
    public static string? NothingToCopy(ComparisonCounts total) =>
        CanCopyDifferent(total) || total.InTheWay.Files > 0 || total.Unreadable.Folders > 0
            ? null
            : "Everything at the source is at the destination, and the same by size and time. A copy would have nothing to do.";

    private static string Files(ulong count) => Counted(count, "file");

    private static string Folders(ulong count) => Counted(count, "folder");

    private static string Counted(ulong count, string noun) => $"{count:N0} {noun}{(count == 1 ? "" : "s")}";
}
