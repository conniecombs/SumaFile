using System.Text.Json.Serialization;

namespace SimpleFile.Core;

public enum SyncItemOutcome { Completed, Failed, Skipped, Protected }
public enum SyncPreviousItem { Versioned, Recycled, PermanentlyRemoved }
public enum SyncRunStatus { Completed, Failed, Cancelled }

/// <summary>A recorded result for one relative path. Keep both is one action with two copies.</summary>
public sealed record SyncResultItem(string Path, SyncAction Action, SyncItemOutcome Outcome, bool Replace = false,
    long Bytes = 0, SyncPreviousItem? Previous = null, string? ConflictPath = null, string? Detail = null,
    string? LeftSha256 = null, string? RightSha256 = null)
{
    [JsonIgnore]
    public string ActionText => SyncRow.ActionText(Action, Replace);

    [JsonIgnore]
    public string StatusText => Outcome switch
    {
        SyncItemOutcome.Completed => Action switch
        {
            SyncAction.CopyRight => Replace ? "Replaced on right" : "Copied right",
            SyncAction.CopyLeft => Replace ? "Replaced on left" : "Copied left",
            SyncAction.DeleteRight => "Removed from right",
            SyncAction.DeleteLeft => "Removed from left",
            SyncAction.KeepBoth => "Kept both",
            _ => ActionText,
        },
        SyncItemOutcome.Failed => "Failed · " + ActionText,
        _ => ActionText,
    };

    [JsonIgnore]
    public string Description
    {
        get
        {
            var previous = Previous switch
            {
                SyncPreviousItem.Versioned => "Previous item kept in versions.",
                SyncPreviousItem.Recycled => "Previous item moved to the Recycle Bin.",
                SyncPreviousItem.PermanentlyRemoved => "Previous item permanently removed.",
                _ => "",
            };
            var copies = ConflictPath is null ? "" : $"Also saved on both sides as {ConflictPath}";
            var size = Bytes > 0 ? $"{EntryPresentation.FormatFileSize((ulong)Bytes)} copied." : "";
            return string.Join(" ", new[] { Detail, previous, size, copies }.Where(s => !string.IsNullOrEmpty(s)));
        }
    }

    internal FileActionRow AsFileRow()
    {
        var detail = Description;
        if (detail.Length == 0) detail = Outcome switch
        {
            SyncItemOutcome.Skipped => "Skipped during review. No change made.",
            SyncItemOutcome.Protected => "Left in place by the sync rules.",
            _ => Action switch
            {
                SyncAction.CopyLeft => "Created in the left folder.",
                SyncAction.CopyRight => "Created in the right folder.",
                _ => Path,
            },
        };
        return new(Path, StatusText, detail, Outcome == SyncItemOutcome.Completed)
        {
            SyncOutcome = Outcome,
        };
    }
}
