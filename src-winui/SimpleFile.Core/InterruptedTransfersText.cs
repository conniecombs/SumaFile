using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// What the message bar says after a start, when the file service cleaned up what a transfer that was cut
/// short (by a crash, a kill or a power cut) had left in its destination folders.
/// </summary>
public static class InterruptedTransfersText
{
    /// <summary>How many of the files, folders or transfers of a sentence are named; the rest are counted.</summary>
    private const int MostNamed = 3;

    /// <summary>
    /// One text for the message bar, or null when there is nothing to say. First what was done, then the
    /// folders that could not be cleaned up, then the transfers whose folders cannot be reached, then the
    /// replaced files that are in the Recycle Bin, and last the files that were kept: their paths end the text.
    /// </summary>
    public static string? Message(InterruptedTransfers result)
    {
        var done = new List<string>(3);
        if (result.FinishedMoves > 0)
        {
            done.Add(Counted(result.FinishedMoves, "moved file finished", "moved files finished"));
        }

        if (result.Removed > 0)
        {
            done.Add(Counted(result.Removed, "leftover removed", "leftovers removed"));
        }

        if (result.Restored > 0)
        {
            done.Add(Counted(result.Restored, "original put back", "originals put back"));
        }

        var sentences = new List<string>(4);
        if (done.Count > 0)
        {
            sentences.Add("An interrupted transfer was cleaned up: " + string.Join(", ", done) + ".");
        }

        var failed = Math.Max(result.FailedCount, result.Failed.Length);
        if (failed > 0)
        {
            var where = result.Failed.Length == 0
                ? failed == 1 ? "after an interrupted transfer failed" : $"after interrupted transfers failed in {failed} folders"
                : failed == 1 ? $"after an interrupted transfer failed in {result.Failed[0]}"
                : $"after interrupted transfers failed in {failed} folders: {Named(result.Failed, failed)}";
            sentences.Add($"Cleaning up {where}; service.log says why. SumaFile will try again at the next start.");
        }

        var unreachable = Math.Max(result.UnreachableCount, result.Unreachable.Length);
        if (unreachable > 0)
        {
            var transfers = unreachable == 1
                ? result.Unreachable.Length == 0
                    ? "An interrupted transfer cannot be cleaned up now: its folders cannot be reached."
                    : $"An interrupted transfer into {result.Unreachable[0]} cannot be cleaned up now: its folders cannot be reached."
                : result.Unreachable.Length == 0
                    ? $"{unreachable} interrupted transfers cannot be cleaned up now: their folders cannot be reached."
                    : $"{unreachable} interrupted transfers cannot be cleaned up now: their folders cannot be reached "
                      + $"(into {Named(result.Unreachable, unreachable)}).";
            sentences.Add(transfers + " SumaFile will look again at each start.");
        }

        var recycled = RecycledCount(result);
        if (recycled > 0)
        {
            var files = recycled == 1
                ? "1 file that was being replaced is in the Recycle Bin and can be restored from there"
                : $"{recycled} files that were being replaced are in the Recycle Bin and can be restored from there";
            sentences.Add(result.Recycled.Length > 0 ? $"{files} ({Named(result.Recycled, recycled)})." : files + ".");
        }

        var kept = KeptCount(result);
        if (kept > 0)
        {
            // After a sentence that names the interrupted transfer, this one need not.
            var whose = sentences.Count > 0 ? "" : " of an interrupted transfer";
            var sentence = kept == 1
                ? $"1 file{whose} was kept because it may be the only copy"
                : $"{kept} files{whose} were kept because they may be the only copy";
            if (result.Kept.Length > 0)
            {
                sentence += ": " + Named(result.Kept, kept);
            }

            sentences.Add(sentence);
        }

        return sentences.Count == 0 ? null : string.Join(" ", sentences);
    }

    /// <summary>
    /// Whether a file was kept, a folder could not be cleaned up, or a replaced file is in the Recycle Bin with
    /// nothing under its name: the message is then a warning, and the user has something to look at.
    /// </summary>
    public static bool IsWarning(InterruptedTransfers result) =>
        KeptCount(result) > 0 || Math.Max(result.FailedCount, result.Failed.Length) > 0 || RecycledCount(result) > 0;

    /// <summary>The first three of <paramref name="paths"/>, and how many more of <paramref name="count"/> there are.</summary>
    private static string Named(string[] paths, int count)
    {
        var named = paths.Take(MostNamed).ToArray();
        var text = string.Join(", ", named);
        return count > named.Length ? $"{text} and {count - named.Length} more" : text;
    }

    /// <summary>The service's count; the list alone when a service does not send one.</summary>
    private static int KeptCount(InterruptedTransfers result) => Math.Max(result.KeptCount, result.Kept.Length);

    /// <summary>As <see cref="KeptCount"/>, for the replaced files that are in the Recycle Bin.</summary>
    private static int RecycledCount(InterruptedTransfers result) =>
        Math.Max(result.RecycledCount, result.Recycled.Length);

    private static string Counted(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";
}
