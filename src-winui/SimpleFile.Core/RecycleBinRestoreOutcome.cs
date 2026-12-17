using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>What a restore of several Recycle Bin items did: where the restored ones are, and which were not.</summary>
public sealed record RecycleBinRestoreOutcome(IReadOnlyList<string> Restored, IReadOnlyList<PathOutcome> Failed)
{
    internal IReadOnlyList<PathOutcome> PathOutcomes { get; init; } = [];

    /// <summary>One line for the status bar or a message.</summary>
    public string Summary()
    {
        var notRestored = FileActionResults.SummarizeFailures(Failed);
        if (Failed.Count == 0)
        {
            return Restored.Count == 1 ? $"Restored to {Restored[0]}" : $"Restored {Restored.Count} item(s)";
        }

        return Restored.Count == 0
            ? $"Nothing was restored: {notRestored}"
            : $"Restored {Restored.Count:N0} of {Restored.Count + Failed.Count:N0} items. Not restored: {notRestored}";
    }
}
