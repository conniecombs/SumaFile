using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private async Task PasteAsFileAsync(string? destination = null, DataPackageView? provided = null)
    {
        if (_workspace is not { FileOps: { } ops } workspace) return;
        var pane = workspace.ActivePane;
        var folder = destination ?? workspace.Pane(pane).Path;
        if (!Path.IsPathFullyQualified(folder) || !DropDestination.CanReceive(folder) || ArchivePaths.IsInsideArchivePath(folder))
        {
            ShowMessage("Paste as file", "Choose a folder on a drive or network share.", InfoBarSeverity.Warning);
            return;
        }

        ClipboardDocument document;
        try
        {
            if (provided is not null) document = await ReadPackageAsync(provided, ReadDocumentAsync);
            else
            {
                var sequence = GetClipboardSequenceNumber();
                var stamp = workspace.Clipboard.Stamp;
                await ReconcileClipboardAsync(workspace, sequence);
                if (_workspace != workspace) return;
                if (sequence != GetClipboardSequenceNumber() || workspace.Clipboard.HasItems && stamp != workspace.Clipboard.Stamp)
                    throw new InvalidOperationException("The clipboard changed. Try again with the new selection.");
                if (workspace.Clipboard.HasItems)
                {
                    var paths = workspace.Clipboard.SourcePaths;
                    document = await Task.Run(() => ClipboardDocument.Paths(paths));
                }
                else document = await ReadPackageAsync(Clipboard.GetContent(), ReadDocumentAsync, 15);
            }
        }
        catch (Exception error)
        {
            ShowMessage("Paste as file", error.Message, InfoBarSeverity.Warning);
            return;
        }

        var picture = document.Png is null ? null :
            await PreviewImageSourceFactory.FromBytesAsync(document.Png, "preview.png",
                Math.Clamp(860 * document.Width / Math.Max(document.Width, document.Height), 1, document.Width));
        if (_workspace != workspace) return;
        var dialog = new PasteDocumentDialog(Content.XamlRoot, document, folder, picture);
        await DialogHost.ShowAsync(dialog);
        if (dialog.Saved is not { } saved) return;

        await FinishDocumentAsync(workspace, pane, ops, folder, saved, "Paste as file");
    }

    private async Task FinishDocumentAsync(ExplorerWorkspace workspace, PaneId pane, FileOperationService ops,
        string folder, SavedDocument saved, string action, string? detail = null)
    {
        if (saved.Revision.Length > 0)
            workspace.Undo.PushCreate(folder, Path.GetFileName(saved.Path), saved.Path, false, ops,
                capturedRevision: saved.Revision, contentAction: action);
        if (_workspace != workspace) return;
        try
        {
            await workspace.RefreshAffectedPanesAsync([folder, saved.Path]);
            if (_workspace != workspace) return;
            SyncFromWorkspace();
            if (pane == workspace.ActivePane && PathRules.SameListedPath(folder, workspace.Active.Path)
                && _search?.IsActiveForPane(pane) != true)
                await RevealListedPathAsync(workspace, pane, saved.Path);
            SetStatusText($"Saved {saved.Path}{detail}" + (saved.Revision.Length == 0 ? " · Undo unavailable" : ""));
        }
        catch (Exception error)
        {
            ShowMessage("File saved", $"Saved {saved.Path}. Refresh failed. {error.Message}", InfoBarSeverity.Warning);
        }
    }

    private static async Task<ClipboardDocument> ReadDocumentAsync(DataPackageView view, CancellationToken token)
    {
        if (view.Contains(StandardDataFormats.StorageItems))
        {
            var items = await view.GetStorageItemsAsync();
            token.ThrowIfCancellationRequested();
            return ClipboardDocument.Paths(items.Select(item => item.Path).ToArray());
        }
        if (view.Contains(StandardDataFormats.Bitmap))
        {
            var bitmap = await view.GetBitmapAsync();
            using var input = await bitmap.OpenReadAsync();
            token.ThrowIfCancellationRequested();
            if (input.Size > ClipboardDocument.ImageLimit) throw new InvalidDataException("Choose an image up to 128 MiB.");
            var decoder = await BitmapDecoder.CreateAsync(input);
            ClipboardDocument.RequireImageSize(decoder.PixelWidth, decoder.PixelHeight, (long)input.Size);
            token.ThrowIfCancellationRequested();
            using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform(), ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
            token.ThrowIfCancellationRequested();
            using var output = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
            encoder.SetSoftwareBitmap(pixels);
            await encoder.FlushAsync();
            token.ThrowIfCancellationRequested();
            ClipboardDocument.RequireImageSize(pixels.PixelWidth, pixels.PixelHeight, (long)output.Size);
            output.Seek(0);
            using var stream = output.AsStreamForRead();
            var png = new byte[(int)output.Size];
            await stream.ReadExactlyAsync(png, token);
            return ClipboardDocument.Image(png, pixels.PixelWidth, pixels.PixelHeight);
        }
        if (view.Contains(StandardDataFormats.Text))
        {
            var text = await view.GetTextAsync();
            token.ThrowIfCancellationRequested();
            return ClipboardDocument.Text(text);
        }
        throw new InvalidDataException("Copy some text, an image or a list of files first.");
    }
}
