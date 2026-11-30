namespace SimpleFile.Core;

/// <summary>What to do with the items of "Unpack folder here" whose names are already taken.</summary>
public enum UnpackCollisionAnswer
{
    /// <summary>The item is called <c>&lt;folder&gt; - &lt;name&gt;</c>.</summary>
    FolderNameInFront,

    /// <summary>The first item keeps the name while it is free; the others get a number, <c>name (1).ext</c>.</summary>
    KeepBothNumbered,

    /// <summary>The item is not moved, and its folder stays with it.</summary>
    LeaveInFolders,
}

/// <summary>
/// A selected folder and the names of what is directly inside it, in the order of its listing, with the names of
/// the items that are hidden (the Hidden or System attribute), which the pane may not show.
/// </summary>
public sealed record UnpackFolderListing(string Path, IReadOnlyList<string> ItemNames, IReadOnlySet<string>? HiddenNames = null);

/// <summary>One item of an unpack: where it is, and the exact path it is moved to.</summary>
public sealed record UnpackMove(string Source, string Destination);

/// <summary>
/// What the question about collisions shows: how many items have a name that is taken and how many of those are
/// hidden, one such name (one the user can see, when there is one) and whether it is hidden, and the selected
/// folders that hold an item of that name.
/// </summary>
public sealed record UnpackCollisions(
    int ItemCount,
    string ExampleName,
    IReadOnlyList<string> ExampleFolders,
    int HiddenCount = 0,
    bool ExampleHidden = false);

/// <summary>
/// The moves of an unpack, in the order of the folders and then of their listings, and the items that stay where
/// they are: because of the answer, or because no name could be given to them.
/// </summary>
public sealed record UnpackPlan(IReadOnlyList<UnpackMove> Moves, IReadOnlyList<string> Left);

/// <summary>
/// Works out what "Unpack folder here" does for one or several folders: every item directly inside a selected
/// folder moves up beside the folders, and an item whose name is taken there gets another name, or stays.
/// <para>
/// A name is taken when an item of another selected folder has it, or when something beside the folders has it:
/// the selected folders themselves are among those, because a folder is removed only after it is emptied. Names
/// are compared without regard to case, as Windows compares them.
/// </para>
/// </summary>
public static class UnpackPlanner
{
    /// <summary>The longest name a file or folder can have, in UTF-16 units.</summary>
    public const int LongestName = 255;

    /// <summary>What stands between the folder's name and the item's: <c>Album 3 - cover.jpg</c>.</summary>
    public const string Separator = " - ";

    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    /// <summary>The names that collide, or null when none does and nobody needs to be asked.</summary>
    /// <param name="folders">The selected folders with what is inside them.</param>
    /// <param name="namesBeside">Every name in the folder that holds the selected folders, theirs included.</param>
    public static UnpackCollisions? Collisions(
        IReadOnlyList<UnpackFolderListing> folders,
        IReadOnlyCollection<string> namesBeside)
    {
        var collides = CollisionTest(folders, namesBeside);
        var colliding = folders
            .SelectMany(folder => folder.ItemNames.Where(collides).Select(name => (Name: name, Hidden: folder.HiddenNames?.Contains(name) == true)))
            .ToArray();
        if (colliding.Length == 0)
        {
            return null;
        }

        // One the user can see, when there is one: album folders often hold hidden files of one name.
        var example = colliding.FirstOrDefault(item => !item.Hidden) is { Name: not null } visible ? visible : colliding[0];
        var holders = folders
            .Where(folder => folder.ItemNames.Contains(example.Name, Names))
            .Select(folder => PathRules.Basename(folder.Path))
            .ToArray();
        return new UnpackCollisions(
            colliding.Length, example.Name, holders, colliding.Count(item => item.Hidden), example.Hidden);
    }

    /// <summary>The moves for <paramref name="answer"/>. Items whose names do not collide keep them whatever it is.</summary>
    /// <param name="parent">The folder that holds the selected folders, where the items go.</param>
    /// <param name="folders">The selected folders with what is inside them.</param>
    /// <param name="namesBeside">Every name in <paramref name="parent"/>, the selected folders' included.</param>
    /// <param name="answer">What to do with the names that collide.</param>
    public static UnpackPlan Plan(
        string parent,
        IReadOnlyList<UnpackFolderListing> folders,
        IReadOnlyCollection<string> namesBeside,
        UnpackCollisionAnswer answer)
    {
        var collides = CollisionTest(folders, namesBeside);
        var taken = new HashSet<string>(namesBeside, Names);
        // The names that are kept come first: a name that is made up below must not be one of them.
        foreach (var name in folders.SelectMany(folder => folder.ItemNames).Where(name => !collides(name)))
        {
            taken.Add(name);
        }

        var moves = new List<UnpackMove>();
        var left = new List<string>();
        foreach (var folder in folders)
        {
            var folderName = PathRules.Basename(folder.Path);
            foreach (var name in folder.ItemNames)
            {
                var source = PathRules.JoinPath(folder.Path, name);
                var given = !collides(name)
                    ? name
                    : answer switch
                    {
                        UnpackCollisionAnswer.FolderNameInFront => InFront(folderName, name, taken),
                        UnpackCollisionAnswer.KeepBothNumbered => taken.Add(name) ? name : Numbered(name, taken),
                        _ => null,
                    };
                if (given is null)
                {
                    left.Add(source);
                }
                else
                {
                    moves.Add(new UnpackMove(source, PathRules.JoinPath(parent, given)));
                }
            }
        }

        return new UnpackPlan(moves, left);
    }

    private static Func<string, bool> CollisionTest(
        IReadOnlyList<UnpackFolderListing> folders,
        IReadOnlyCollection<string> namesBeside)
    {
        var beside = new HashSet<string>(namesBeside, Names);
        var holders = new Dictionary<string, int>(Names);
        foreach (var name in folders.SelectMany(folder => folder.ItemNames))
        {
            holders[name] = holders.GetValueOrDefault(name) + 1;
        }

        return name => beside.Contains(name) || holders.GetValueOrDefault(name) > 1;
    }

    /// <summary>
    /// The item's name with its folder's name in front; with a number when that is taken as well; the plain name
    /// with a number when the long form does not fit. Null when nothing fits.
    /// </summary>
    private static string? InFront(string folderName, string name, HashSet<string> taken)
    {
        var inFront = folderName + Separator + name;
        if (inFront.Length <= LongestName)
        {
            if (taken.Add(inFront))
            {
                return inFront;
            }

            if (Numbered(inFront, taken) is { } numbered)
            {
                return numbered;
            }
        }

        return Numbered(name, taken);
    }

    /// <summary>The first free <c>name (n).ext</c>, which is then taken; null when it would be too long.</summary>
    private static string? Numbered(string name, HashSet<string> taken)
    {
        var numbered = TransferConflictComparisonLoader.NextName(name, taken.Contains);
        if (numbered.Length == 0 || numbered.Length > LongestName)
        {
            return null;
        }

        taken.Add(numbered);
        return numbered;
    }
}
