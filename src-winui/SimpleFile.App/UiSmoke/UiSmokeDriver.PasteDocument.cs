#if DEBUG
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace SimpleFile.App;

internal sealed partial class UiSmokeDriver
{
    // Exercise real WinRT formats without publishing a package to the user's clipboard.
    private async Task SmokePasteDocumentAsync(string root, List<object> results)
    {
        var workspace = _session.Workspace!;
        var folder = Directory.CreateDirectory(Path.Combine(root, "Clippings")).FullName;
        await workspace.NavigatePaneAsync(PaneId.Primary, folder);
        workspace.ActivatePane(PaneId.Primary);
        _session.SyncFromWorkspace();
        const string title = "Paste as file";
        var old = Path.Combine(folder, "Taken.txt");
        await File.WriteAllTextAsync(old, "original");
        var snippet = new DataPackage();
        snippet.SetText("Project handoff\nReview the blue labels.\r\nCheck the exported notes. ✓");
        var opening = _files.PasteAsFileAsync(provided: snippet.GetView());
        var dialog = (PasteDocumentDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
        T Part<T>(string key) => (T)dialog.FindName(key);
        try
        {
            var name = Part<TextBox>("FileName");
            name.Text = "NUL";
            await SmokeWaitAsync(() => !dialog.IsPrimaryButtonEnabled, "invalid device name refused");
            name.Text = "Taken.txt";
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled, "valid name");
            SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
            await SmokeWaitAsync(() => Part<TextBlock>("Problem").Text.Contains("taken"), "collision notice");
            name.Text = "Handoff.txt";
            Part<ComboBox>("FormatChoice").SelectedIndex = 1;
            Part<ComboBox>("Endings").SelectedIndex = 1;
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && Part<TextBlock>("Problem").Visibility == Visibility.Collapsed,
                "corrected name");
            await Task.Delay(225);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "paste-text.png"));
            SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
            await opening.WaitAsync(TimeSpan.FromSeconds(10));
            var saved = Path.Combine(folder, name.Text);
            var bytes = await File.ReadAllBytesAsync(saved);
            SmokeAssert(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) && await File.ReadAllTextAsync(saved)
                == "Project handoff\r\nReview the blue labels.\r\nCheck the exported notes. ✓", "Saved bytes did not match the preview.");
            SmokeAssert(await File.ReadAllTextAsync(old) == "original" && workspace.Undo.NextUndoDescription?.Contains("Handoff") == true,
                "An existing file was changed or Undo is missing.");
            await SmokeWaitAsync(() => _selection.ActiveSelectedRows.Any(row => row.Path == saved), "new document selected");

            var storage = new DataPackage { RequestedOperation = DataPackageOperation.Move };
            storage.SetStorageItems([await StorageFile.GetFileFromPathAsync(saved), await StorageFile.GetFileFromPathAsync(old)]);
            var offer = await _files.ReadPackageAsync(storage.GetView(), _files.ReadFilePackageAsync);
            SmokeAssert(offer?.Operation == ClipboardOperation.Cut && offer.SourcePaths.SequenceEqual([saved, old]),
                "The file package lost paths or changed the requested operation.");
            var paths = await _files.ReadPackageAsync(storage.GetView(), _files.ReadDocumentAsync);
            SmokeAssert(paths.Preview == saved + "\r\n" + old, "The path document changed the order of the files.");

            var image = await StorageFile.GetFileFromPathAsync(Path.Combine(root, "review-catalog.png"));
            var picture = new DataPackage();
            picture.SetBitmap(RandomAccessStreamReference.CreateFromFile(image));
            opening = _files.PasteAsFileAsync(folder, picture.GetView());
            dialog = (PasteDocumentDialog)await SmokeOpenDialogAsync(_window.Content.XamlRoot, title);
            Part<TextBox>("FileName").Text = "Library";
            await SmokeWaitAsync(() => dialog.IsPrimaryButtonEnabled && Part<Image>("Picture").ActualHeight > 20,
                "PNG preview");
            await Task.Delay(220);
            await SmokeCaptureAsync(dialog, Path.Combine(root, "paste-picture.png"));
            SmokeInvoke(SmokeDialogButton(dialog, "PrimaryButton"));
            await opening.WaitAsync(TimeSpan.FromSeconds(10));
            using var file = File.OpenRead(Path.Combine(folder, "Library.png"));
            using var original = File.OpenRead(image.Path);
            var decoder = await BitmapDecoder.CreateAsync(file.AsRandomAccessStream());
            var source = await BitmapDecoder.CreateAsync(original.AsRandomAccessStream());
            SmokeAssert(decoder.DecoderInformation.CodecId == BitmapDecoder.PngDecoderId &&
                decoder.PixelWidth == source.PixelWidth && decoder.PixelHeight == source.PixelHeight,
                "The PNG lost its format or original dimensions.");

            var waiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                await _files.ReadPackageAsync(snippet.GetView(), (_, _) => waiting.Task, 1);
                throw new InvalidOperationException("A stalled provider was not timed out.");
            }
            catch (TimeoutException) { }
            finally { waiting.SetResult(true); }
            results.Add(new { scenario = "paste-as-file", text = true, paths = 2, existingKept = true, providerTimeout = true,
                png = new { decoder.PixelWidth, decoder.PixelHeight } });
        }
        finally { if (dialog.IsLoaded) SmokeCloseDialog(dialog); }
    }
}
#endif
