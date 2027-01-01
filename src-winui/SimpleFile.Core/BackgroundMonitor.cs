using SimpleFile.Ipc;

namespace SimpleFile.Core;

// The window serializes polls, commands and disposal. A replacement
// controller always loads the ledger before accepting another user action.
internal sealed class BackgroundMonitor(bool safeMode, JobObject? containment = null) : IAsyncDisposable
{
    private readonly BackgroundSupervisorWatch _supervisor = new();
    private PilotDesktopController? _controller;

    internal Task<BackgroundClosePlan> InspectCloseAsync(CancellationToken ct) =>
        _controller is { Connected: true } && _supervisor.Ready
            ? _controller.InspectCloseAsync(ct)
            : throw new IOException("Cannot check transfers on the original connection.");

    internal async Task<PilotDesktopState> UpdateAsync(bool manual,
        Func<PilotDesktopController, CancellationToken, Task>? action, CancellationToken ct, Guid? selected = null)
    {
        ct.ThrowIfCancellationRequested();
        if (action is not null)
        {
            if (_controller is not { Connected: true } || !_supervisor.Ready)
                throw new IOException("The transfer session changed. Refresh before using a control.");
            // Never put an explicit command in the reconnect path.
            await action(_controller, ct).ConfigureAwait(false);
        }
        if (_controller is { Connected: true } && _supervisor.Ready)
        {
            try { return await _controller.RefreshAsync(manual || action is not null, ct, selected).ConfigureAwait(false); }
            catch (Exception error) when (action is null && !ct.IsCancellationRequested &&
                (error is IpcException { Kind: IpcErrorKind.Transport } ||
                    error is OperationCanceledException or TimeoutException && !_supervisor.Ready))
            {
                // Retry the observation once. A live owner permits only a
                // new connection to its own engine, never a new launch.
            }
        }

        var pending = _controller?.HasPendingReply == true;
        if (_controller is not null) await _controller.DisposeAsync().ConfigureAwait(false);
        _controller = null;
        ct.ThrowIfCancellationRequested();
        var session = await BackgroundRuntime.OpenAsync(ct, containment, _supervisor).ConfigureAwait(false);
        _controller = new(BackgroundTransfers.Install, BackgroundTransfers.Profile, safeMode, attached: session);
        var state = await _controller.RefreshAsync(true, ct).ConfigureAwait(false);
        return pending ? state with { LostReply = true } : state;
    }

    public async ValueTask DisposeAsync()
    {
        _supervisor.Dispose();
        if (_controller is not null) await _controller.DisposeAsync().ConfigureAwait(false);
    }
}
