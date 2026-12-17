using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace SimpleFile.Core;

/// <summary>One per window. Run on the UI thread so event arguments can be handled before the first await.</summary>
internal sealed class UiActionRunner(Action<string, string> showError, Action<string>? diagnostic = null)
{
    private bool _closed;
    private bool _reporting;

    // Work already in flight can still finish, including cleanup, but the controls are no longer usable.
    internal void Close() => _closed = true;

    internal async Task RunAsync(string title, Func<Task> action, Action<string>? showInline = null,
        [CallerMemberName] string caller = "")
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException cancelled)
        {
            // A declined prompt can also end an operation without signalling its token.
            // Keep these quiet but leave a diagnostic for unexpected cancellation.
            if (!cancelled.CancellationToken.IsCancellationRequested) RecordFailure(cancelled, caller);
        }
        catch (Exception error)
        {
            RecordFailure(error, caller);
            if (_closed || _reporting) return;
            _reporting = true;
            try
            {
                if (showInline is null) showError(title, error.Message);
                else showInline(error.Message);
            }
            catch (Exception reportingError)
            {
                // A failed notification must never trigger another notification.
                RecordFailure(reportingError, nameof(showError));
            }
            finally
            {
                _reporting = false;
            }
        }
    }

    internal void RecordFailure(Exception error, [CallerMemberName] string caller = "")
    {
        try
        {
            // Titles, messages and stacks can include file names, queries or remote connection details.
            var entry = $"UI {caller}: {error.GetType().Name} (0x{error.HResult:X8})";
            if (diagnostic is null) Log.Pending.Writer.TryWrite(entry);
            else diagnostic(entry);
        }
        catch (Exception) { /* Logging is best effort, independent of showing the error. */ }
    }

    // Shared by all windows. Queue only the short diagnostic, never the exception or window.
    private static class Log
    {
        internal static readonly Channel<string> Pending = Channel.CreateBounded<string>(
            new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });

        static Log()
        {
            _ = Task.Run(async () =>
            {
                await foreach (var entry in Pending.Reader.ReadAllAsync()) StartupLog.Record(entry, null);
            });
        }
    }
}
