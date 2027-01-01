using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal enum HandoffTarget { Update, BackgroundTransfers }

// Every continuation is on the window dispatcher. A stale idle observation
// must never authorize closing a window after a save or a download.
internal sealed class WindowHandoff(
    HandoffTarget target,
    Func<(int Active, int Queued)> counts, Func<bool> otherWork,
    Func<Task<string>> verifyTransfers, Func<Task<UpdateWorkspaceCheckpoint?>> save, Action close)
{
    private UpdateWorkspaceCheckpoint? _checkpoint;
    private string? _transfers;

    internal string? Blocked()
    {
        var (active, queued) = counts();
        if (target == HandoffTarget.BackgroundTransfers)
        {
            if (active < 0 || queued < 0) return "Couldn’t confirm transfer status. Try switching again.";
            if (active != 0 || queued != 0) return "Finish or cancel transfers before switching to background transfers.";
            return otherWork() ? "Close Settings and finish other SumaFile operations before switching." : null;
        }
        return UpdateInstallGuard.TransferBlock(active, queued) ?? (otherWork()
            ? "Finish other SumaFile operations before installing the update." : null);
    }

    private async Task<string?> CheckIdleAsync(bool preparing)
    {
        var reason = Blocked();
        if (reason is not null || target != HandoffTarget.Update) return reason;
        try
        {
            var current = await verifyTransfers();
            if (current.Length != 64 || !current.All(char.IsAsciiHexDigitLower))
                return UpdateTransferCheckpoint.Unavailable;
            if (preparing) _transfers = current;
            else if (current != _transfers)
                return "Saved transfers changed during download. Review the queue before closing SumaFile.";
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
            or System.Text.Json.JsonException or ArgumentException or OperationCanceledException or OverflowException
            or System.Security.Cryptography.CryptographicException)
        {
            return UpdateTransferCheckpoint.Unavailable;
        }
        return Blocked();
    }

    internal async Task<string?> PrepareAsync()
    {
        _checkpoint = null;
        _transfers = null;
        if (await CheckIdleAsync(preparing: true) is { } reason) return reason;
        var saved = await save();
        if (Blocked() is { } pending) return pending;
        if (target == HandoffTarget.Update && saved?.IsCurrent() != true)
            return UpdateWorkspaceCheckpoint.Changed;
        _checkpoint = saved;
        return null;
    }

    internal UpdateOffer ForInstallation(UpdateOffer offer) =>
        target == HandoffTarget.Update && _checkpoint is { } saved && _transfers is not null
        ? offer with { ProfileSha256 = saved.ProfileSha256, TransfersSha256 = _transfers }
        : throw new InvalidOperationException("Save the workspace before installing the update.");

    internal async Task<string?> CloseAfterLaunchAsync()
    {
        if (await CheckIdleAsync(preparing: false) is { } reason) return reason;
        if (target == HandoffTarget.Update && _checkpoint?.IsCurrent() != true)
            return "The workspace changed during download. Review your changes before closing SumaFile.";
        close();
        return null;
    }
}
