using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Stops the entire plan. An ordinary per-file error would allow other staged
/// replacements and later batches to run. Only the affected batch is retained
/// for review, with final names and no instructions to publish or replay it.
/// </summary>
internal sealed class SyncTransferHold(string destination, TransferItemRequest[] items, Exception? cause = null)
    : Exception($"Sync stopped. Review the source and destination before continuing. {destination}", cause)
{
    internal string Destination => destination;
    internal TransferItemRequest[] Items => items;
    internal SavedTransfer? Saved { get; private set; }
    internal string? SaveError { get; private set; }

    // A disconnect during a Windows rename or retirement leaves its result
    // ambiguous. Win32 handle calls wrap the native code, File APIs return
    // HRESULT_FROM_WIN32. A sharing violation or name collision stays local.
    internal static bool Disconnected(Exception error)
    {
        if (error is IpcException ipc)
            return TransferHoldReview.LostReply(ipc) || TransferHoldReview.Required(ipc.Message);
        if (error is not IOException) return false;
        var code = error.InnerException is System.ComponentModel.Win32Exception native
            ? native.NativeErrorCode
            : (uint)error.HResult >> 16 == 0x8007 ? error.HResult & 0xffff : 0;
        return code is 21 or 53 or 54 or 59 or 64 or 67 or 121 or 995 or 1117 or 1167 or 1231 or 1236;
    }

    internal static async Task CheckRootsAsync(SyncPair pair, TransferQueueStore store,
        Func<string, string, CancellationToken, Task<string>> review, CancellationToken token)
    {
        // Check before pruning old stages, creating folders or retiring a file.
        // Either side can receive writes in a two-way sync or Keep both.
        var roots = new[] { pair.Left, pair.Right };
        if (await Task.Run(() => roots.Any(root => store.HasPendingReview(root, null)), token).ConfigureAwait(false))
            throw new IOException("Open Unfinished transfers to review this destination before syncing.");
        foreach (var root in roots)
        {
            if ((await TransferHoldReview.CheckAsync(review, root, "", token).ConfigureAwait(false)).Length > 0)
                throw new SyncTransferHold(root, []);
        }
    }

    internal void Save(TransferQueueStore store)
    {
        try
        {
            using var ticket = store.Reserve(items.Select(item => item.Source).ToArray(),
                destination, false, items, null, syncReview: true);
            Saved = ticket.Header;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            // Keep the live row reviewable even if local storage is unavailable.
            SaveError = $"Could not save this review for restart. {e.Message}";
        }
    }
}
