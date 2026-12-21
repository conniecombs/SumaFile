using Microsoft.UI.Dispatching;
using SimpleFile.PluginSdk;

namespace SimpleFile.App;

internal sealed class PluginLabelFolder(
    string root, bool recursive, DispatcherQueue dispatcher, PluginLabelEdits edits,
    Func<bool> current) : IPluginLabelFolder
{
    private int _closed;
    public string Root { get; } = root;

    public void Dispose() => Interlocked.Exchange(ref _closed, 1);

    private bool Available() => Volatile.Read(ref _closed) == 0 && current();

    public Task<PluginLabel[]> ListLabelsAsync(CancellationToken ct) =>
        PluginUiDispatch.EnqueueAsync(dispatcher, () => Available() ? edits.ListAsync(ct)
            : throw new InvalidOperationException("Open the original folder and resume the run."));

    public Task<int> AddLabelsAsync(PluginLabelAddition[] additions, CancellationToken ct)
    {
        var snapshot = PluginLabelEdits.Snapshot(additions);
        return PluginUiDispatch.EnqueueAsync(dispatcher, () =>
            edits.AddAsync(snapshot, ct, new PluginLabelEdits.Folder(Root, recursive, Available)));
    }
}
