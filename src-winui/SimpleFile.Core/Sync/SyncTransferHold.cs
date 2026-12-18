using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// Stop the current sync before dependent replacements or deletes. Preserve
/// the affected paths in the result without reserving either directory.
/// </summary>
internal sealed class SyncTransferHold(string destination, TransferItemRequest[] items, Exception? cause = null)
    : Exception($"Sync stopped. Compare the folders again before starting a new sync. {destination}", cause)
{
    internal string Destination => destination;
    internal TransferItemRequest[] Items => items;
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
}
