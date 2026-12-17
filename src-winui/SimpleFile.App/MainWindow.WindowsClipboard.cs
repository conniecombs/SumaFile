using System.Runtime.InteropServices;
using SimpleFile.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private sealed record ClipboardTransferPayload(
        ClipboardOperation Operation,
        string[] SourcePaths,
        bool IsInternal);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    // Keep delayed rendering on a separate pair of workers. A provider may ignore
    // cancellation, so it keeps its slot until it actually returns.
    private static readonly PathProbe DataReaders = new();

    private static async Task<T> ReadPackageAsync<T>(DataPackageView content,
        Func<DataPackageView, CancellationToken, Task<T>> read, int seconds = 8)
    {
        try
        {
            return await DataReaders.RunAsync("", token => read(content, token), TimeSpan.FromSeconds(seconds));
        }
        catch (TimeoutException)
        {
            throw new TimeoutException("The source app didn’t respond in time. Copy the items again and retry.");
        }
    }

    /// <summary>
    /// Custom clipboard format carrying the <see cref="ClipboardState.Stamp"/> of the export, so the
    /// app can tell whether the system clipboard still holds what SumaFile last copied.
    /// </summary>
    private const string ClipboardStampFormat = "SumaFile.ClipboardStamp";

    private void AttachWindowsClipboard()
    {
        Clipboard.ContentChanged += OnWindowsClipboardContentChanged;
    }

    private void DetachWindowsClipboard()
    {
        Clipboard.ContentChanged -= OnWindowsClipboardContentChanged;
    }

    private void OnWindowsClipboardContentChanged(object? sender, object e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            var workspace = _workspace;
            if (workspace is null || !workspace.Clipboard.HasItems)
            {
                return;
            }

            try
            {
                await ReconcileClipboardAsync(workspace, GetClipboardSequenceNumber());
                if (_workspace == workspace && !workspace.Clipboard.HasItems) SyncFromWorkspace();
            }
            catch (Exception)
            {
                // A busy clipboard is inconclusive. Check again before using it.
            }
        });
    }

    private async Task ReconcileClipboardAsync(ExplorerWorkspace workspace, uint sequence)
    {
        var clipboard = workspace.Clipboard;
        if (!clipboard.HasItems) return;
        var expected = clipboard.Stamp;
        if (_clipboardExport is { } pending && pending.Stamp == expected)
        {
            if (pending.Sequence != sequence) clipboard.Clear();
            return;
        }
        string? stamp = null;
        if (clipboard.IsSystemSynced)
        {
            var content = Clipboard.GetContent();
            if (content.Contains(ClipboardStampFormat))
                stamp = await ReadPackageAsync(content, async (view, _) => await view.GetDataAsync(ClipboardStampFormat) as string, 3);
        }
        if (_workspace == workspace && clipboard.Stamp == expected && sequence == GetClipboardSequenceNumber())
            workspace.Clipboard.ReconcileWith(stamp, sequence);
    }

    private static bool HasWindowsFileClipboardContent()
    {
        try
        {
            var content = Clipboard.GetContent();
            return content.Contains(StandardDataFormats.StorageItems);
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> TrySetWindowsFileClipboardAsync(
        string[] paths,
        bool[] folders,
        ClipboardOperation operation,
        string stamp,
        uint sequence,
        Func<bool> stillCurrent)
    {
        try
        {
            var package = new DataPackage
            {
                RequestedOperation = operation == ClipboardOperation.Cut
                    ? DataPackageOperation.Move
                    : DataPackageOperation.Copy,
            };

            package.SetText(string.Join(Environment.NewLine, paths));
            package.SetData(ClipboardStampFormat, stamp);

            var items = await ResolveStorageItemsAsync(paths, folders);
            if (items.Count != paths.Length) return false;
            package.SetStorageItems(items);

            // Resolving the items took a while. A copy or cut made since has the clipboard now, and this older
            // one must not replace it.
            if (!stillCurrent())
            {
                return true;
            }

            if (sequence != GetClipboardSequenceNumber()) return false;
            Clipboard.SetContent(package);
            try { Clipboard.Flush(); }
            catch (Exception) { /* SetContent succeeded. Windows may need us to stay open. */ }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<ClipboardTransferPayload?> ReadPasteSourceAsync(ExplorerWorkspace workspace)
    {
        try
        {
            var clipboard = workspace.Clipboard;
            var initial = clipboard.Stamp;
            var sequence = GetClipboardSequenceNumber();
            await ReconcileClipboardAsync(workspace, sequence);
            if (_workspace != workspace || sequence != GetClipboardSequenceNumber()
                || clipboard.HasItems && initial != clipboard.Stamp)
                throw new InvalidOperationException("The clipboard changed. Paste again to use the new selection.");
            if (clipboard.HasItems)
                return new ClipboardTransferPayload(clipboard.Operation, clipboard.SourcePaths, IsInternal: true);

            var payload = await ReadPackageAsync(Clipboard.GetContent(), ReadFilePackageAsync);
            if (_workspace != workspace || clipboard.HasItems || sequence != GetClipboardSequenceNumber())
                throw new InvalidOperationException("The clipboard changed. Paste again to use the new selection.");
            if (payload is null || payload.SourcePaths.Length == 0)
                throw new InvalidDataException("Copy files or a list of full paths first. Use Paste as file for text or pictures.");
            return payload;
        }
        catch (Exception error)
        {
            SetStatusText($"Paste stopped. {error.Message}");
            return null;
        }
    }

    private static async Task<ClipboardTransferPayload?> ReadFilePackageAsync(DataPackageView content, CancellationToken token)
    {
        if (content.Contains(StandardDataFormats.StorageItems))
        {
            var operation = content.RequestedOperation == DataPackageOperation.Move
                ? ClipboardOperation.Cut
                : ClipboardOperation.Copy;
            return new(operation, await ReadStoragePathsAsync(content, token), IsInternal: false);
        }

        if (!content.Contains(StandardDataFormats.Text)) return null;
        var paths = ClipboardFiles.ParseText(await content.GetTextAsync(), token);
        return new(ClipboardOperation.Copy, await ClipboardFiles.VerifyAsync(paths, token), IsInternal: false);
    }

    private static async Task<string[]> ReadStoragePathsAsync(DataPackageView content, CancellationToken token)
    {
        var items = await content.GetStorageItemsAsync();
        var paths = ClipboardFiles.Parse(items.Select(item => item.Path), token);
        return await ClipboardFiles.VerifyAsync(paths, token);
    }

    // The views already know which paths are folders. Resolve the items together on a
    // worker, with a single deadline. A partial cut must never reach another program.
    private static Task<List<IStorageItem>> ResolveStorageItemsAsync(string[] paths, bool[] folders) =>
        PathProbe.Shared.RunAsync(paths[0], async token =>
        {
            var items = new List<IStorageItem>(paths.Length);
            for (var index = 0; index < paths.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var path = paths[index];
                if (folders[index]) items.Add(await StorageFolder.GetFolderFromPathAsync(path));
                else items.Add(await StorageFile.GetFileFromPathAsync(path));
            }
            return items;
        }, TimeSpan.FromSeconds(8));

}
