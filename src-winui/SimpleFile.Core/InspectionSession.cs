namespace SimpleFile.Core;

/// <summary>
/// An inspection owns its work from the first read through dismissal, even if the dialog never opens.
/// Call from the presenting thread. A later inspection of the same kind supersedes this one.
/// </summary>
internal sealed class InspectionSession : IDisposable
{
    private readonly UtilityOperationRegistry _operations;
    private readonly Func<bool> _stillCurrent;
    private readonly CancellationTokenSource _source;
    private Action? _release;
    private bool _disposed;

    internal InspectionSession(UtilityOperationRegistry operations, string kind, Func<bool> stillCurrent)
    {
        _operations = operations;
        _stillCurrent = stillCurrent;
        _source = operations.Begin(kind);
        Token = _source.Token;
    }

    internal CancellationToken Token { get; }
    internal bool IsCurrent => !_disposed && !Token.IsCancellationRequested && _stillCurrent();

    // A decoder can finish after navigation, cancellation or a window closing. Its native view
    // still needs to be released even when it will never become the visible preview.
    internal bool AcceptPreview(CancellationToken request, Action? release)
    {
        if (request.IsCancellationRequested || !IsCurrent)
        {
            release?.Invoke();
            return false;
        }

        ClearPreview();
        _release = release;
        return true;
    }

    internal void ClearPreview()
    {
        var release = _release;
        _release = null;
        release?.Invoke();
    }

    internal void Cancel()
    {
        if (!_disposed) _source.Cancel();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _source.Cancel(); }
        finally
        {
            _operations.Finish(_source);
            ClearPreview();
        }
    }
}
