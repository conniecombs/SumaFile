namespace SimpleFile.Core;

/// <summary>
/// What an unpack did.
/// </summary>
/// <param name="Folders">How many folders were to be unpacked.</param>
/// <param name="Remaining">The selected folders that are still there, in the order they were given.</param>
/// <param name="Moved">Items that were moved out of their folders.</param>
/// <param name="LeftForNames">Items that were not moved because their names are taken.</param>
/// <param name="NotMoved">Items that should have moved and could not.</param>
/// <param name="Cancelled">The question was cancelled, or the move was stopped.</param>
/// <param name="NotMovedName">The name of one item that could not be moved; null when none is to blame.</param>
/// <param name="NotMovedReason">Why it could not, in the file service's words.</param>
public sealed record UnpackOutcome(
    int Folders,
    IReadOnlyList<string> Remaining,
    int Moved,
    int LeftForNames,
    int NotMoved,
    bool Cancelled,
    string? NotMovedName = null,
    string? NotMovedReason = null);

/// <summary>
/// What "Unpack folder here" says: in the menu, in the question about names that are taken, and in the message
/// after an unpack that left something where it was.
/// </summary>
public static class UnpackText
{
    /// <summary>How many folders the result message names before it counts the rest.</summary>
    private const int MostFoldersNamed = 3;

    /// <summary>Why folders from a search, in different places, are not unpacked together.</summary>
    public const string NotInOnePlace = "Only folders that are in the same folder can be unpacked together.";

    /// <summary>The menu entry: "Unpack folder here", "Unpack 5 folders here".</summary>
    public static string MenuLabel(int folders) => folders == 1 ? "Unpack folder here" : $"Unpack {folders} folders here";

    /// <summary>The title of the question, and the name of the Undo step.</summary>
    public static string Title(int folders) => folders == 1 ? "Unpack folder" : $"Unpack {folders} folders";

    /// <summary>The question's text: how many items collide, and one of them with the folders that hold it.</summary>
    public static string Question(UnpackCollisions collisions)
    {
        var holders = collisions.ExampleFolders;
        var where = holders.Count switch
        {
            0 => "",
            1 => holders[0],
            2 => $"{holders[0]} and {holders[1]}",
            3 => $"{holders[0]}, {holders[1]} and {holders[2]}",
            _ => $"{holders[0]}, {holders[1]} and {holders.Count - 2} more folders",
        };
        if (collisions.ItemCount == 1)
        {
            var only = where.Length == 0 ? collisions.ExampleName : $"{collisions.ExampleName} (in {where})";
            return collisions.HiddenCount == 1
                ? $"1 hidden item has a name that is already taken: {only}."
                : $"1 item has a name that is already taken: {only}.";
        }

        var hidden = collisions.HiddenCount switch
        {
            0 => "",
            _ when collisions.HiddenCount == collisions.ItemCount => collisions.ItemCount == 2 ? " (both hidden)" : " (all hidden)",
            _ => $" ({collisions.HiddenCount} of them hidden)",
        };
        var inside = (collisions.ExampleHidden, where.Length) switch
        {
            (true, 0) => " (hidden)",
            (true, _) => $" (hidden, in {where})",
            (false, 0) => "",
            (false, _) => $" (in {where})",
        };
        return $"{collisions.ItemCount} items have names that are already taken{hidden}, for example {collisions.ExampleName}{inside}.";
    }

    /// <summary>The words of an answer.</summary>
    public static string OptionLabel(UnpackCollisionAnswer answer) => answer switch
    {
        UnpackCollisionAnswer.FolderNameInFront => "Put the folder's name in front",
        UnpackCollisionAnswer.KeepBothNumbered => "Keep both, numbered",
        _ => "Leave them in their folders",
    };

    /// <summary>What the question's example would be called with this answer; empty when it would not move.</summary>
    public static string OptionExample(UnpackCollisionAnswer answer, UnpackCollisions collisions) => answer switch
    {
        UnpackCollisionAnswer.FolderNameInFront when collisions.ExampleFolders.Count > 0 =>
            collisions.ExampleFolders[0] + UnpackPlanner.Separator + collisions.ExampleName,
        UnpackCollisionAnswer.KeepBothNumbered =>
            TransferConflictComparisonLoader.NextName(collisions.ExampleName, _ => false),
        _ => "",
    };

    /// <summary>An answer as a screen reader reads it: its words, and the example when there is one.</summary>
    public static string OptionSpoken(UnpackCollisionAnswer answer, UnpackCollisions collisions)
    {
        var example = OptionExample(answer, collisions);
        return example.Length == 0 ? OptionLabel(answer) : $"{OptionLabel(answer)}, for example {example}";
    }

    /// <summary>
    /// The message after an unpack, or null when there is nothing to say: everything was unpacked, or the unpack
    /// was stopped before it changed anything.
    /// </summary>
    public static string? Result(UnpackOutcome outcome)
    {
        var remaining = outcome.Remaining.Count;
        var allDone = remaining == 0 && outcome.LeftForNames == 0 && outcome.NotMoved == 0;
        var nothingDone = outcome.Cancelled && remaining == outcome.Folders
            && outcome.Moved == 0 && outcome.LeftForNames == 0 && outcome.NotMoved == 0;
        if (allDone || nothingDone)
        {
            return null;
        }

        var one = outcome.Folders == 1;
        var sentences = new List<string>(5);
        if (outcome.Moved > 0)
        {
            sentences.Add(outcome.Moved == 1 ? "1 item was unpacked." : $"{outcome.Moved} items were unpacked.");
        }

        if (outcome.LeftForNames > 0)
        {
            var where = one ? "the folder" : outcome.LeftForNames == 1 ? "its folder" : "their folders";
            sentences.Add(outcome.LeftForNames == 1
                ? $"1 item was left in {where} because its name is taken."
                : $"{outcome.LeftForNames} items were left in {where} because their names are taken.");
        }

        if (outcome.NotMoved > 0)
        {
            sentences.Add(NotMoved(outcome));
        }

        if (outcome.Cancelled)
        {
            sentences.Add("The unpack was stopped.");
        }

        if (remaining > 0)
        {
            // Without a reason above, every item moved and the folder still could not go: something was put
            // into it meanwhile, or the system refused.
            var reasonGiven = outcome.LeftForNames > 0 || outcome.NotMoved > 0 || outcome.Cancelled;
            sentences.Add(one ? (reasonGiven ? "The folder is still there." : "The folder could not be removed.") : Folders(outcome, reasonGiven));
        }

        return string.Join(" ", sentences);
    }

    /// <summary>How many items could not be moved, and why one of them could not, in the file service's words.</summary>
    private static string NotMoved(UnpackOutcome outcome)
    {
        var reason = outcome.NotMovedReason?.Trim().TrimEnd('.');
        var count = outcome.NotMoved == 1 ? "1 item could not be moved" : $"{outcome.NotMoved} items could not be moved";
        return (outcome.NotMovedName, string.IsNullOrEmpty(reason)) switch
        {
            (_, true) => count + ".",
            // No item is to blame: the move as a whole failed.
            (null, false) => $"{count}: {reason}.",
            ({ } name, false) when outcome.NotMoved == 1 => $"{name} could not be moved: {reason}.",
            ({ } name, false) => $"{count}, among them {name}: {reason}.",
        };
    }

    /// <summary>
    /// The sentence about the folders that stay, when there were several: how many, and the first three by name.
    /// One folder was named by the user a moment ago, and is not named again.
    /// </summary>
    private static string Folders(UnpackOutcome outcome, bool reasonGiven)
    {
        var remaining = outcome.Remaining.Count;
        var which = remaining == outcome.Folders
            ? (outcome.Folders == 2 ? "Both folders" : $"All {outcome.Folders} folders")
            : $"{remaining} of {outcome.Folders} folders";
        var verb = !reasonGiven ? "could not be removed"
            : remaining == 1 && remaining != outcome.Folders ? "is still there"
            : "are still there";
        var named = outcome.Remaining.Take(MostFoldersNamed).Select(PathRules.Basename);
        var more = remaining > MostFoldersNamed ? $" and {remaining - MostFoldersNamed} more" : "";
        return $"{which} {verb}: {string.Join(", ", named)}{more}.";
    }
}
