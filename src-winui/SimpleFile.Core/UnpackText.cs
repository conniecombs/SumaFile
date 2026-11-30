namespace SimpleFile.Core;

/// <summary>
/// What an unpack did.
/// </summary>
/// <param name="Folders">How many folders were to be unpacked.</param>
/// <param name="Remaining">The selected folders that are still there, in the order they were given.</param>
/// <param name="LeftForNames">Items that were not moved because their names are taken.</param>
/// <param name="NotMoved">Items that should have moved and could not.</param>
/// <param name="Cancelled">The question was cancelled, or the move was stopped.</param>
public sealed record UnpackOutcome(
    int Folders,
    IReadOnlyList<string> Remaining,
    int LeftForNames,
    int NotMoved,
    bool Cancelled);

/// <summary>
/// What "Unpack folder here" says: in the menu, in the question about names that are taken, and in the message
/// after an unpack that left something where it was.
/// </summary>
public static class UnpackText
{
    /// <summary>How many folders the result message names before it counts the rest.</summary>
    private const int MostFoldersNamed = 3;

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
        var example = where.Length == 0 ? collisions.ExampleName : $"{collisions.ExampleName} (in {where})";
        return collisions.ItemCount == 1
            ? $"1 item has a name that is already taken: {example}."
            : $"{collisions.ItemCount} items have names that are already taken, for example {example}.";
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

    /// <summary>
    /// The message after an unpack, or null when there is nothing to say: every folder was unpacked, or the
    /// unpack was stopped before it changed anything.
    /// </summary>
    public static string? Result(UnpackOutcome outcome)
    {
        var remaining = outcome.Remaining.Count;
        var nothingDone = outcome.Cancelled && remaining == outcome.Folders
            && outcome.LeftForNames == 0 && outcome.NotMoved == 0;
        if (remaining == 0 || nothingDone)
        {
            return null;
        }

        var sentences = new List<string>(5)
        {
            outcome.Folders == 1
                ? "The folder was not unpacked."
                : $"{outcome.Folders - remaining} of {outcome.Folders} folders were unpacked.",
        };
        if (outcome.LeftForNames > 0)
        {
            sentences.Add(outcome.LeftForNames == 1
                ? "1 item was left in its folder because its name is taken."
                : $"{outcome.LeftForNames} items were left in their folders because their names are taken.");
        }

        if (outcome.NotMoved > 0)
        {
            sentences.Add(outcome.NotMoved == 1 ? "1 item could not be moved." : $"{outcome.NotMoved} items could not be moved.");
        }

        if (outcome.Cancelled)
        {
            sentences.Add("The unpack was stopped.");
        }

        // One folder was named by the user a moment ago; several are told apart here.
        if (outcome.Folders > 1)
        {
            var named = outcome.Remaining.Take(MostFoldersNamed).Select(PathRules.Basename);
            var more = remaining > MostFoldersNamed ? $" and {remaining - MostFoldersNamed} more" : "";
            sentences.Add($"Still there: {string.Join(", ", named)}{more}.");
        }

        return string.Join(" ", sentences);
    }
}
