namespace SimpleFile.Core;

internal enum HandoffTarget { Update, BackgroundTransfers }

// Every continuation is on the window dispatcher. A stale idle observation
// must never authorize closing a window after a save or a download.
internal sealed class WindowHandoff(
    HandoffTarget target,
    Func<(int Active, int Queued)> counts, Func<bool> otherWork, Func<Task> save, Action close)
{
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

    internal async Task<string?> PrepareAsync()
    {
        if (Blocked() is { } reason) return reason;
        await save();
        return Blocked();
    }

    internal string? CloseAfterLaunch()
    {
        if (Blocked() is { } reason) return reason;
        close();
        return null;
    }
}
