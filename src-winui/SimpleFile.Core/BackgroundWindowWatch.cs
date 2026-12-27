using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SimpleFile.Core;

// This observer lives under the existing engine supervisor lease. Losing
// readiness is never enough to restart a window. Only a witnessed exit of
// the registered, same-session process can authorize one replacement.
internal sealed class BackgroundWindowWatch : IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;

    internal BackgroundWindowWatch(string profile, string root) =>
        _worker = Task.Run(() => RunAsync(profile, root, _stop.Token));

    private static async Task RunAsync(string profile, string root, CancellationToken ct)
    {
        using var changed = BackgroundWindowSession.Changed(profile);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var status = PilotUiLifetime.Status(profile);
                using var current = OpenWindow(root, status);
                if (current is not null) await MonitorAsync(profile, root, current, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // A damaged registration, inaccessible process or unobserved
                // exit puts UI recovery in manual mode. Never affect the engine.
                Console.Error.WriteLine($"Window recovery unavailable ({error.GetType().Name}).");
            }
            // A new user launch signals the event. No periodic disk scans
            // while the engine runs unattended.
            if (WaitHandle.WaitAny([changed, ct.WaitHandle]) != 0) return;
        }
    }

    private static Process? OpenWindow(string root, PilotUiStatus status)
    {
        if (!status.Running || status.Pid is not int pid) return null;
        var process = Process.GetProcessById(pid);
        try
        {
            using var self = Process.GetCurrentProcess();
            _ = process.SafeHandle;
            if (process.HasExited || process.StartTime.ToFileTimeUtc() != status.Created ||
                process.SessionId != self.SessionId ||
                !string.Equals(process.MainModule?.FileName, Path.Combine(root, "SumaFile.exe"),
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The active background window changed.");
            return process;
        }
        catch { process.Dispose(); throw; }
    }

    private static async Task MonitorAsync(string profile, string root, Process window, CancellationToken ct)
    {
        using var pulse = BackgroundWindowSession.Pulse(window);
        var exited = window.WaitForExitAsync(ct);
        while (await Task.WhenAny(exited, Task.Delay(PilotReadiness.Interval, ct)).ConfigureAwait(false) != exited)
        {
            ct.ThrowIfCancellationRequested();
            if (window.HasExited) break;
            if (!PilotUiLifetime.Status(profile).Running) return;
            PilotUiLifetime.Observe(profile, window, pulse.WaitOne(0));
        }
        await exited.ConfigureAwait(false);
        var status = PilotUiLifetime.RecordExit(profile, window, ShuttingDown());
        if (!status.CanRestart || status.ManualOnly || ShuttingDown()) return;
        await Task.Delay(status.RetryAfter, ct).ConfigureAwait(false);
        var latest = PilotUiLifetime.Status(profile);
        if (!latest.CanRestart || latest.Pid != status.Pid || latest.Created != status.Created || ShuttingDown()) return;

        var start = new ProcessStartInfo(Path.Combine(root, "SumaFile.exe"))
        {
            WorkingDirectory = root, UseShellExecute = false, ArgumentList = { "--background-transfers" },
        };
        // No inherited folder selection, one-shot action or restart of an
        // external command. The UI restores only its protected checkpoint.
        foreach (var name in new[] { "SUMAFILE_BACKGROUND_INPUT", "SUMAFILE_BACKGROUND_OUTPUT",
            "SUMAFILE_SWITCH_TO_BACKGROUND", "SUMAFILE_ENGINE_EXPLORER_SESSION" })
            start.Environment.Remove(name);
        ct.ThrowIfCancellationRequested();
        using var replacement = Process.Start(start) ?? throw new IOException("Could not start the recovery window.");
        PilotUiLifetime.RecordLaunch(profile, replacement);
        using var changed = BackgroundWindowSession.Changed(profile);
        changed.Set();
    }

    private static bool ShuttingDown() => GetSystemMetrics(0x2000) != 0; // SM_SHUTTINGDOWN

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int index);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        try { await _worker.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        finally { _stop.Dispose(); }
    }
}
