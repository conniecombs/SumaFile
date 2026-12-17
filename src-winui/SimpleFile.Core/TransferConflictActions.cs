namespace SimpleFile.Core;

/// <summary>
/// The answers to a conflict as the file service reads them. Two of them are rules that the service settles file
/// by file: replace the existing file when the incoming one is newer, or when the two differ.
/// </summary>
public static class TransferConflictActions
{
    public const string Replace = "replace";
    public const string Skip = "skip";
    public const string KeepBoth = "keep-both";

    /// <summary>Replace when the incoming file was changed later than the existing one, by more than two seconds; else skip.</summary>
    public const string ReplaceOlder = "replace-older";

    /// <summary>Skip when the two files count as the same by the check mode; else replace.</summary>
    public const string ReplaceDifferent = "replace-different";

    /// <summary>
    /// Whether an existing file can be replaced under this answer. Undo does not bring a replaced file back, and
    /// of two items aimed at one destination only the first may replace what is there.
    /// </summary>
    public static bool MayReplace(string? action) =>
        string.Equals(action, Replace, StringComparison.OrdinalIgnoreCase)
        || string.Equals(action, ReplaceOlder, StringComparison.OrdinalIgnoreCase)
        || string.Equals(action, ReplaceDifferent, StringComparison.OrdinalIgnoreCase);
}
