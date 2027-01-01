using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using SimpleFile.Core;

namespace SimpleFile.App;

public sealed partial class MainWindow
{
    private const string WindowArgument = "--window-session";
    private readonly Guid? _windowSession = WindowSession();
    private NamedPipeClientStream? _windowPipe;

    private static Guid? WindowSession()
    {
        var args = Environment.GetCommandLineArgs();
        return args.Length == 3 && args[1] == WindowArgument && Guid.TryParseExact(args[2], "N", out var id) ? id : null;
    }

    private static string SessionPipe(Guid id) => $"SumaFile.Window.{id:N}";

    private Task NewWindowAsync() => OpenWindowAsync(null, false);

    private async Task OpenWindowAsync(PaneTab? tabId, bool detach, Action<Process>? started = null)
    {
        if (_engineRoute is not null)
        {
            SetStatusText("Use the current window for engine copies.");
            return;
        }
        if (_workspace is not { } workspace) return;
        var pane = tabId?.Pane ?? workspace.ActivePane;
        var layout = workspace.LayoutForWindow(pane, tabId?.TabId);
        if (layout is null) throw new InvalidOperationException("Choose a folder tab to open in a new window.");
        var id = Guid.NewGuid();
        using var pipe = new NamedPipeServerStream(SessionPipe(id), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo
        {
            FileName = Environment.ProcessPath ?? throw new IOException("Could not find the running copy of SumaFile."),
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        // Only numeric placement is needed before the new window is shown.
        // The last saved position may belong to an entirely different screen.
        var here = AppWindow.Position;
        var size = AppWindow.Size;
        start.Environment[WindowOrigin] = JsonSerializer.Serialize(new WindowPlacement(
            new ScreenRect(here.X, here.Y, size.Width, size.Height),
            AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
                { State: Microsoft.UI.Windowing.OverlappedPresenterState.Maximized }));
        start.ArgumentList.Add(WindowArgument);
        start.ArgumentList.Add(id.ToString("N"));
#if DEBUG
        start.Environment.Remove("SIMPLEFILE_UI_SMOKE_ROOT");
#endif
        using var process = Process.Start(start) ?? throw new IOException("Could not start a new window.");
        started?.Invoke(process);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        process.EnableRaisingEvents = true;
        process.Exited += (_, _) => { try { deadline.Cancel(); } catch (ObjectDisposedException) { } };
        try
        {
            var token = deadline.Token;
            await pipe.WaitForConnectionAsync(token);
            if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) || pid != process.Id)
                throw new IOException("Could not verify the new window.");
            // Send only this tab, over a private pipe. Paths and history stay out
            // of process arguments, environment variables and temporary files.
            var payload = JsonSerializer.SerializeToUtf8Bytes(layout);
            if (payload.Length > MaxLayoutSize) throw new InvalidDataException("This tab has too much history to move.");
            await pipe.WriteAsync(BitConverter.GetBytes(payload.Length), token);
            await pipe.WriteAsync(payload, token);
            var reply = new byte[1];
            await pipe.ReadExactlyAsync(reply, token);
            if (reply[0] != 1) throw new IOException("The new window could not load this folder. The tab stayed open.");
            if (!detach || tabId is not { } moving || _workspace != workspace) return;
            var current = workspace.CopyTab(pane, moving.TabId);
            if (current is null || current.Pinned || !PathRules.PathsEqual(current.Path, layout.Primary.Path)
                || workspace.Pane(pane).IsNavigating || current.HistoryIndex != layout.Primary.Tabs[0].HistoryIndex
                || !current.History.SequenceEqual(layout.Primary.Tabs[0].History))
            {
                SetStatusText("The original tab changed while the window opened. Kept it here too.");
                return;
            }
            await workspace.CloseTabAsync(moving.TabId, pane);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new IOException("The new window did not confirm the folder. The tab stayed open.");
        }
    }

    private const int MaxLayoutSize = 4 * 1024 * 1024;

    private async Task<WorkspaceLayout?> ReadWindowLayoutAsync()
    {
        if (_engineRoute is not null) return _engineRoute.InitialLayout;
        if (_windowSession is not { } id) return null;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var pipe = new NamedPipeClientStream(".", SessionPipe(id), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(deadline.Token);
            var length = new byte[4];
            await pipe.ReadExactlyAsync(length, deadline.Token);
            var size = BitConverter.ToInt32(length);
            if (size is <= 0 or > MaxLayoutSize) throw new InvalidDataException("Invalid window layout size.");
            var bytes = new byte[size];
            await pipe.ReadExactlyAsync(bytes, deadline.Token);
            var layout = JsonSerializer.Deserialize<WorkspaceLayout>(bytes);
            if (layout?.Primary?.Tabs is not { Count: 1 } || layout.DualPaneEnabled
                || string.IsNullOrWhiteSpace(layout.Primary.Path) || layout.Primary.Path != layout.Primary.Tabs[0]?.Path)
                throw new InvalidDataException("Invalid window layout.");
            _windowPipe = pipe;
            return layout;
        }
        catch { pipe.Dispose(); throw; }
    }

    private async Task ConfirmWindowAsync(ExplorerWorkspace workspace, bool cancelled)
    {
        using var pipe = Interlocked.Exchange(ref _windowPipe, null);
        if (pipe is null) return;
        var opened = !cancelled && workspace.InitialWindowLayout is { } requested
            && string.IsNullOrEmpty(workspace.ErrorMessage) && !workspace.Primary.IsNavigating
            && PathRules.PathsEqual(workspace.Primary.Path, requested.Primary.Path);
        try { await pipe.WriteAsync(new byte[] { opened ? (byte)1 : (byte)0 }).ConfigureAwait(false); }
        catch (IOException) { } // The original window may have closed.
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
}
