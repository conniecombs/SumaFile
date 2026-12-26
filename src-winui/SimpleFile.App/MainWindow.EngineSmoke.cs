#if SUMAFILE_PILOT_DESKTOP
using System.Text.Json;
using Microsoft.UI.Xaml;
using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private bool _explorerSmoke;

    // Exercise the real MainWindow command without activating the shell,
    // loading plugins or restoring real user folders.
    internal void RunEngineExplorerSmoke()
    {
        _explorerSmoke = true;
        Activated -= OnActivated;
        Closed -= OnClosed;
        AppWindow.Closing -= FinishQueueOnClosing;
        AppWindow.Move(new Windows.Graphics.PointInt32(-30000, -30000));
        RootGrid.Loaded += CheckEngineExplorer;
        AppWindow.Show(false);
    }

    private async void CheckEngineExplorer(object sender, RoutedEventArgs args)
    {
        RootGrid.Loaded -= CheckEngineExplorer;
        var layout = _engineRoute!.InitialLayout;
        var report = Path.Combine(Path.GetDirectoryName(layout.Primary.Path)!, "explorer-result.json");
        string? failure = null;
        string? operationId = null;
        try
        {
            await using var backend = CreateBrowserSession();
            await backend.StartAsync();
            var client = backend.Client ?? throw new IOException("No browser service.");
            var listing = await client.ListDirectoryAsync(layout.Primary.Path);
            if (listing.Entries.Single().Name != "explorer-smoke.bin")
                throw new IOException("Cannot browse the input folder.");
            try
            {
                await client.CreateDirectoryAsync(layout.Secondary.Path, "forbidden");
                throw new IOException("The browser service accepted a file mutation.");
            }
            catch (IpcException error) when (error.Code == Protocol.ErrInvalidRequest) { }
            try
            {
                await client.InvokeAsync(Protocol.CreateDirectoryMethod, new { path = layout.Secondary.Path, name = "raw" });
                throw new IOException("The browser service accepted a raw mutation.");
            }
            catch (IpcException error) when (error.Code == Protocol.ErrInvalidRequest) { }
            if ((await client.ListDirectoryAsync(layout.Secondary.Path)).Entries.Single().Name != "sentinel.txt")
                throw new IOException("Unexpected write through the browser service.");
            var fileOps = new FileOperationService(client, OperationJournal.CreateDefault());
            _workspace = new ExplorerWorkspace(backend, fileOps) { InitialWindowLayout = layout };
            _transfer = new TransferManagerViewModel();
            var source = Path.Combine(layout.Primary.Path, "explorer-smoke.bin");
            var result = await TransferWithConflictAsync([source], layout.Secondary.Path, move: false);
            var row = _transfer.Operations.Single();
            if (!row.EngineCopy || result != TransferRunStatus.Completed ||
                !Guid.TryParseExact(row.OperationId, "N", out _))
                throw new IOException($"Explorer copy returned {result}. {row.ErrorMessage}");
            operationId = row.OperationId;
        }
        catch (Exception error) { failure = error.ToString(); }
        finally
        {
            _workspace = null;
            _transfer = null;
            using var file = File.Open(report, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, new { operationId, failure });
            file.Flush(true);
            Close();
        }
    }
}
#endif
