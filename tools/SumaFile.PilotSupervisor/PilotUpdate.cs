using System.Text.Json;
using SimpleFile.Core;

// Offline test coordinator only. Input names a disposable installation in
// this session's temporary folder. It cannot nominate an arbitrary executable.
internal static class PilotUpdate
{
    private sealed record Request(string Root, PilotConsent Consent, PilotRelease Target, string? InterruptAfter);

    internal static async Task<int> RunBridgeAsync(string legacyRoot)
    {
        using var build = new PilotGeneration(AppContext.BaseDirectory);
        if (legacyRoot != Environment.GetEnvironmentVariable("SUMAFILE_BRIDGE_TEST_ROOT") ||
            Path.GetFullPath(legacyRoot) != legacyRoot || Directory.GetParent(legacyRoot) is not { } parent) return 2;
        var install = Path.Combine(parent.FullName, "pilot-install");
        if (PilotBridge.LegacyRoot(install) != legacyRoot) return 2;
        var installation = new PilotInstallation(install);
        using var file = FileRevision.OpenOrdinaryFile(Path.Combine(install, PilotBridge.Request));
        if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || file.Length is <= 0 or > 32768) return 2;
        var request = JsonSerializer.Deserialize<Request>(file, PilotInstallation.Strict);
        if (request?.Root != install || request.Consent.BridgeSignature is null ||
            request.InterruptAfter is not (null or "Quiescing" or "Draining" or "Ready" or "Trial" or
                "Committed" or "RollingBack" or "Stable")) return 2;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var result = await installation.ActivateAsync(build, request.Target, request.Consent, deadline.Token,
            cut: phase =>
            {
                if (request.InterruptAfter == phase.ToString()) Environment.Exit(73);
            }, startupMode: request.InterruptAfter == nameof(PilotPhase.RollingBack) ? "fail" : "normal");
        if (request.InterruptAfter == "Stable" && result.Phase == PilotPhase.Stable) Environment.Exit(73);
        if (result.Phase != PilotPhase.Stable) return 5;
        // Activation retries return the recorded outcome. Before reporting
        // success verify that both shortcuts can still open that generation.
        installation.ResolveBridge(build, request.Consent);
        return 0;
    }

    internal static async Task<int> RunAsync(string mode)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        using var build = new PilotGeneration(AppContext.BaseDirectory);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var input = new byte[32769];
        var count = await Console.OpenStandardInput().ReadAtLeastAsync(input, input.Length,
            throwOnEndOfStream: false, deadline.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        if (count is 0 or >= 32769) return 2;
        if (mode == "--prepare-trial")
        {
            var stage = JsonSerializer.Deserialize<PilotPreparation>(input.AsSpan(0, count), PilotInstallation.Strict);
            if (stage is null) return 2;
            await PilotOfflineFeed.PrepareAsync(build, stage, deadline.Token);
            return 0;
        }
        var recover = mode == "--recover-trial";
        var request = JsonSerializer.Deserialize<Request>(input.AsSpan(0, count), PilotInstallation.Strict);
        if (request?.Consent is null || request.Target is null || request.Consent.BridgeSignature is not null ||
            Path.GetFullPath(request.Root) != request.Root ||
            Directory.GetParent(request.Root) is not { } fixture) return 2;
        var portable = PilotPortable.IsFixtureRoot(request.Root);
        if (!portable && (!fixture.Name.StartsWith("sf-managed-", StringComparison.Ordinal) ||
            !string.Equals(fixture.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                StringComparison.OrdinalIgnoreCase))) return 2;
        var installation = new PilotInstallation(request.Root)
        {
            InteractiveDrain = request.InterruptAfter is null && !recover,
            ShadowReady = phase =>
            {
                if (request.InterruptAfter == $"{phase}Shadow") Environment.Exit(73);
            },
        };
        var current = installation.Read();
        if (portable != (current.PortableDigest is not null)) return 2;
        if (mode == "--feed-trial" && (portable || current.Registration is not null ||
            current.Selected.IncludeData != request.Target.IncludeData)) return 2;
        if (recover)
        {
            if (request.InterruptAfter is not null) return 2;
            var recovered = await installation.RecoverAsync(build, request.Consent);
            Console.WriteLine(recovered.Phase);
            return recovered.AllowsLaunch ? 0 : 5;
        }
        void Interrupt(PilotPhase phase)
        {
            // Simulate loss of this process, bypassing managed finally blocks.
            if (request.InterruptAfter == phase.ToString()) Environment.Exit(73);
        }
        var startup = request.InterruptAfter is nameof(PilotPhase.RollingBack) or "RollingBackShadow" ? "fail" : "normal";
        using var feed = mode == "--feed-trial" ? await PilotOfflineFeed.OpenAsync(request.Root, deadline.Token) : null;
        var result = feed is null
            ? await installation.ActivateAsync(build, request.Target, request.Consent, deadline.Token,
                cut: Interrupt, startupMode: startup)
            : await installation.ActivateFeedAsync(build, feed, request.Target, request.Consent, deadline.Token,
                cut: Interrupt, startupMode: startup);
        Console.WriteLine(result.Phase);
        return result.Phase == PilotPhase.Stable ? 0 : 5;
    }
}
