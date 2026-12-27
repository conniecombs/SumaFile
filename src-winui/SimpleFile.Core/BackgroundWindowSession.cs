using System.Diagnostics;

namespace SimpleFile.Core;

// The control window registers its own PID. Only the installed supervisor
// may adopt that process and restart it. No paths or commands are accepted
// from an event, command line or workspace document during recovery.
internal sealed class BackgroundWindowSession : IDisposable
{
    private readonly string _profile;
    private readonly EventWaitHandle? _pulse;
    internal bool SafeMode { get; }
    internal string? Diagnostic { get; }
    internal PilotWorkspaceCheckpoint? Workspace { get; }

    internal BackgroundWindowSession()
    {
        _profile = BackgroundTransfers.OpenOrCreate();
        try
        {
            using var process = Process.GetCurrentProcess();
            var previous = PilotUiLifetime.Status(_profile);
            var current = PilotUiLifetime.RecordLaunch(_profile, process);
            SafeMode = current.SafeMode;
            Diagnostic = previous.CrashSignature;
            _pulse = Pulse(process);
            using var changed = Changed(_profile);
            changed.Set();
        }
        catch (InvalidDataException)
        {
            // Damage to UI-only metadata cannot stop a live engine or cause
            // repeated launches. Keep a manual read-only monitor available.
            SafeMode = true;
            Diagnostic = "Automatic window recovery is unavailable.";
        }
        if (!SafeMode) Workspace = PilotWorkspaceCheckpoint.Load(_profile);
    }

    internal static EventWaitHandle Pulse(Process process) => new(false, EventResetMode.AutoReset,
        $@"Local\SumaFile.BackgroundReady.{process.Id}.{process.StartTime.ToFileTimeUtc()}");

    internal static EventWaitHandle Changed(string profile) => new(false, EventResetMode.AutoReset,
        @"Local\SumaFile.BackgroundWindow." + PilotEndpoint.Identity(profile));

    internal void Ready() => _pulse?.Set();

    internal static void Save(string input, string output) =>
        PilotWorkspaceCheckpoint.Save(BackgroundTransfers.Profile, new WorkspaceLayout
        {
            DualPaneEnabled = true,
            Primary = new() { Path = input },
            Secondary = new() { Path = output },
        }, []);

    public void Dispose()
    {
        if (_pulse is null) return;
        _pulse.Dispose();
        using var process = Process.GetCurrentProcess();
        try { PilotUiLifetime.Disarm(_profile, process); }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { }
    }
}
