using Microsoft.UI.Xaml.Controls;
using SimpleFile.Core;
using System.Diagnostics;

namespace SimpleFile.App;

internal static class BackgroundActivation
{
    private const string Flag = "--background-transfers";
    private const string Switching = "SUMAFILE_SWITCH_TO_BACKGROUND";
    internal static bool Selected { get; private set; }

    internal static bool Select(string[] arguments, bool fixture)
    {
        if (arguments.Contains(Flag))
        {
            if (fixture || arguments is not [_, Flag])
                throw new InvalidDataException("Use --background-transfers on its own.");
            // An explicit switch from the Transfer menu starts the new host
            // before closing the old one. Do not kill or detach other writers.
            var wait = Environment.GetEnvironmentVariable(Switching) == "1";
            Environment.SetEnvironmentVariable(Switching, null);
            var timer = Stopwatch.StartNew();
            while (true)
            {
                try { WriterModeGate.ProtectBackground(); break; }
                catch (IOException) when (wait && timer.Elapsed < TimeSpan.FromSeconds(15)) { Thread.Sleep(150); }
            }
            return Selected = true;
        }
        try { WriterModeGate.ProtectProcess(fixture); }
        catch (IOException) when (!fixture && arguments.Length == 1)
        {
            // A plain relaunch can reattach to a surviving engine. Never
            // reinterpret a shell verb or a file-open argument as a request.
            WriterModeGate.ProtectBackground();
            BackgroundTransfers.RequireProfile(BackgroundTransfers.Profile);
            return Selected = true;
        }
        return false;
    }

    internal static async Task SwitchAsync(MainWindow window, ExplorerWorkspace workspace, WindowHandoff handoff)
    {
        if (handoff.Blocked() is { } blocked) throw new InvalidOperationException(blocked);
        using var runtime = await Task.Run(() => new PilotGeneration(BackgroundTransfers.Install, background: true));
        if (handoff.Blocked() is { } changed) throw new InvalidOperationException(changed);
        var dialog = new ContentDialog
        {
            XamlRoot = window.Content.XamlRoot,
            Title = "Switch to background transfers?",
            Content = "SumaFile will close this window and open a two-pane workspace for local NTFS drives. " +
                "Close other SumaFile windows first. Plugins and ordinary commands stay off until you stop background mode.",
            PrimaryButtonText = "Switch",
            CloseButtonText = "Keep this window",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await DialogHost.ShowAsync(dialog) != ContentDialogResult.Primary) return;
        if (await handoff.PrepareAsync() is { } reason) throw new InvalidOperationException(reason);
        var start = new ProcessStartInfo(Path.Combine(runtime.Root, "SumaFile.exe"), Flag)
            { UseShellExecute = false, WorkingDirectory = runtime.Root };
        start.Environment[Switching] = "1";
        start.Environment["SUMAFILE_BACKGROUND_INPUT"] = workspace.Primary.Path;
        start.Environment.Remove("SUMAFILE_BACKGROUND_OUTPUT");
        if (workspace.DualPaneEnabled) start.Environment["SUMAFILE_BACKGROUND_OUTPUT"] = workspace.Secondary.Path;
        using var child = Process.Start(start) ?? throw new IOException("Cannot start background transfers.");
        if (await handoff.CloseAfterLaunchAsync() is { } deferred) throw new InvalidOperationException(deferred);
    }
}
