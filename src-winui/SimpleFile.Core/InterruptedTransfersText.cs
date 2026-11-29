using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// What the message bar says after a start, when the file service cleaned up what a transfer that was cut
/// short (by a crash, a kill or a power cut) had left in its destination folders.
/// </summary>
public static class InterruptedTransfersText
{
    /// <summary>How many of the files that were kept are named; the rest are counted.</summary>
    private const int MostNamed = 3;

    /// <summary>
    /// One text for the message bar, or null when there is nothing to say. First what was done, then the
    /// folders that could not be looked into, and last the files that were kept: their paths end the text.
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

        var sentences = new List<string>(3);
        if (done.Count > 0)
        {
            sentences.Add("An interrupted transfer was cleaned up: " + string.Join(", ", done) + ".");
        }

        if (result.Unreachable > 0)
        {
            sentences.Add(
                Counted(result.Unreachable, "folder", "folders")
                + " of an interrupted transfer cannot be reached now; SumaFile will look again at the next start.");
        }

        var kept = KeptCount(result);
        if (kept > 0)
        {
            // After a sentence that names the interrupted transfer, this one need not.
            var whose = sentences.Count > 0 ? "" : " of an interrupted transfer";
            var sentence = kept == 1
                ? $"1 file{whose} was kept because it may be the only copy"
                : $"{kept} files{whose} were kept because they may be the only copy";
            var named = result.Kept.Take(MostNamed).ToArray();
            if (named.Length > 0)
            {
                sentence += ": " + string.Join(", ", named);
                if (kept > named.Length)
                {
                    sentence += $" and {kept - named.Length} more";
                }
            }

            sentences.Add(sentence);
        }

        return sentences.Count == 0 ? null : string.Join(" ", sentences);
    }

    /// <summary>Whether a file was kept: the message is then a warning, and the user has something to look at.</summary>
    public static bool KeptSomething(InterruptedTransfers result) => KeptCount(result) > 0;

    /// <summary>The service's count; the list alone when a service does not send one.</summary>
    private static int KeptCount(InterruptedTransfers result) => Math.Max(result.KeptCount, result.Kept.Length);

    private static string Counted(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";
}
