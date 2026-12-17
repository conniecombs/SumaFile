namespace SimpleFile.PluginHost.Backend;

/// <summary>
/// The operations one plugin backend has open in the Transfers list. Once the backend has closed, no operation is
/// taken on any more: a <c>progress_begin</c> that was on its way when the backend stopped used to add its row
/// after the rows were failed, and that row stayed "running" for good.
/// </summary>
internal sealed class PluginOperations
{
    private readonly object _gate = new();
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    private bool _closed;

    /// <summary>Takes <paramref name="id"/> on. False when the backend has closed: the caller fails the row.</summary>
    public bool TryAdd(string id)
    {
        lock (_gate)
        {
            return !_closed && _open.Add(id);
        }
    }

    public bool Contains(string id)
    {
        lock (_gate)
        {
            return _open.Contains(id);
        }
    }

    public bool Remove(string id)
    {
        lock (_gate)
        {
            return _open.Remove(id);
        }
    }

    /// <summary>The backend has closed: the operations still open, which are let go here.</summary>
    public IReadOnlyList<string> Close()
    {
        lock (_gate)
        {
            _closed = true;
            string[] open = [.. _open];
            _open.Clear();
            return open;
        }
    }
}
