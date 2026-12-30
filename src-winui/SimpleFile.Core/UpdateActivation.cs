namespace SimpleFile.Core;

// The private Setup helper owns both events. Only the ordinary desktop
// launched for this update can report that its workspace is usable.
internal sealed class UpdateActivation
{
    private const string Variable = "SUMAFILE_SETUP_ACTIVATION";
    private readonly string? _checkpoint;
    private string? _token;

    private UpdateActivation(string token, string? checkpoint) => (_token, _checkpoint) = (token, checkpoint);

    internal static UpdateActivation? Take(string[] arguments)
    {
        var token = Environment.GetEnvironmentVariable(Variable);
        if (token is null) return null;
        // Never pass the challenge to a service, plugin or child window.
        Environment.SetEnvironmentVariable(Variable, null);
        // Portable startup probes send just the nonce. A checked update
        // includes the original checkpoint. Never discard a malformed
        // checkpoint and accidentally open the profile as a portable probe.
        var separator = token.IndexOf(':');
        var checkpoint = separator < 0 ? null : token[(separator + 1)..];
        if (separator >= 0) token = token[..separator];
        if (arguments.Length != 1 || !Guid.TryParseExact(token, "N", out var id)
            || id == Guid.Empty || token != id.ToString("N"))
        {
            if (checkpoint is not null) throw new InvalidDataException("Invalid Setup startup request.");
            return null;
        }
        return new(token, checkpoint);
    }

    internal void VerifyBeforeStartup(string? metadata, CancellationToken ct)
    {
        if (_checkpoint is null) return;
        if (string.IsNullOrEmpty(metadata)) throw new InvalidDataException("Missing update workspace.");
        UpdateInstallGuard.VerifyStoppedProfile(metadata, _checkpoint, ct);
    }

    internal void Connected(string? servicePath, bool connected) =>
        Signal(connected && servicePath == Path.Combine(AppContext.BaseDirectory, ServiceLocator.ExecutableName));

    internal void Failed() => Signal(false);

    private void Signal(bool ready)
    {
        // A window can close while startup is awaiting the service.
        var token = Interlocked.Exchange(ref _token, null);
        if (token is null) return;
        var result = ready ? "Ready" : "Failed";
        try
        {
            using var signal = EventWaitHandle.OpenExisting($@"Local\SumaFile.SetupActivation.v1.{token}.{result}");
            signal.Set();
        }
        catch (Exception error) when (error is WaitHandleCannotBeOpenedException or UnauthorizedAccessException or IOException)
        {
            // Setup can time out or exit independently. Never create a
            // replacement event or interrupt an otherwise usable window.
        }
    }
}
