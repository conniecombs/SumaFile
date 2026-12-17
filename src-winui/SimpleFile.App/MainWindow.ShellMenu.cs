using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using SimpleFile.Core;

namespace SimpleFile.App;

internal sealed record ShellMenuRequest(string Folder, string[] Paths, int X, int Y, bool Extended, bool InspectOnly)
{
    public static bool Supported(string folder, IEnumerable<string> paths)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)
            || PathRules.IsRecycleBinPath(folder)) return false;
        string? parent = null;
        foreach (var path in paths)
        {
            if (!Path.IsPathFullyQualified(path) || Path.GetDirectoryName(path) is not { } directory) return false;
            parent ??= directory;
            if (!PathRules.PathsEqual(directory, parent)) return false;
        }
        return true;
    }
}

public sealed partial class MainWindow
{
    private async Task ShowWindowsMenuAsync()
    {
        if (_workspace is not { } workspace) return;
        var pane = workspace.ActivePane;
        var folder = workspace.Active.Path;
        var paths = SelectedRowsForPane(pane).Select(r => r.Path).ToArray();
        if (!ShellMenuRequest.Supported(folder, paths))
            throw new InvalidOperationException("Choose Windows files in one folder to open their shell menu.");
        GetCursorPos(out CursorPoint cursor);
        var request = new ShellMenuRequest(folder, paths, cursor.X, cursor.Y,
            IsKeyDown(Windows.System.VirtualKey.Shift), false);
        await RunShellMenuAsync(request);
        if (_workspace == workspace && workspace.ActivePane == pane && PathRules.PathsEqual(folder, workspace.Active.Path))
            await workspace.RefreshAsync();
    }

    // A shell extension can block or crash inside a menu. Keep it in a dedicated
    // STA process with no connection to the workspace, settings or file service.
    private static async Task<int> RunShellMenuAsync(ShellMenuRequest request)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(request);
        if (data.Length > ShellMenuHost.MaxBytes) throw new IOException("This selection is too large for the Windows menu.");
        var id = Guid.NewGuid();
        using var pipe = new NamedPipeServerStream(ShellMenuHost.PipeName(id), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? throw new IOException("Could not locate SumaFile."),
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(ShellMenuHost.Argument);
        start.ArgumentList.Add(id.ToString("N"));
#if DEBUG
        start.Environment.Remove("SIMPLEFILE_UI_SMOKE_ROOT");
#endif
        using var process = Process.Start(start) ?? throw new IOException("The Windows menu could not start.");
        if (!request.InspectOnly) AllowSetForegroundWindow(process.Id);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var token = timeout.Token;
            await pipe.WaitForConnectionAsync(token);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != process.Id)
                throw new IOException("The shell menu process could not be verified.");
            await pipe.WriteAsync(BitConverter.GetBytes(data.Length), token);
            await pipe.WriteAsync(data, token);
            var ready = new byte[4];
            await pipe.ReadExactlyAsync(ready, token);
            var count = BitConverter.ToInt32(ready);
            if (count <= 0) throw new IOException("No Windows menu was available for this location.");
            // Once displayed the menu has no deadline. A user may take time to
            // choose a verb or respond to a shell dialog.
            await process.WaitForExitAsync();
            if (process.ExitCode != 0) throw new IOException("Windows could not complete the selected command.");
            return count;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            if (!process.HasExited) process.Kill();
            throw new IOException("A Windows context menu extension took too long to respond.");
        }
        catch (EndOfStreamException)
        {
            throw new IOException("Windows could not open a menu for this selection.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);
    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);
}
