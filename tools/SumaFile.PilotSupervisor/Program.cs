using SimpleFile.Core;

// Fixture-only, unelevated runtime supervisor. Never reads or writes a ticket,
// opens a user's desktop profile or terminates a process on a timeout.
try
{
    try { WriterModeGate.ProtectProcess(engine: true); }
    catch (IOException)
    {
        Console.Error.WriteLine("Cannot join SumaFile writer mode. Close ordinary SumaFile windows and running tasks.");
        return 3;
    }
    if (args is ["--update-trial" or "--recover-trial" or "--prepare-trial" or "--feed-trial"])
        return await PilotUpdate.RunAsync(args[0]);
    if (args is ["--bridge-trial", var legacyRoot])
        return await PilotUpdate.RunBridgeAsync(legacyRoot);
    if (args is ["--resolve-bridge", var install] && Console.IsOutputRedirected)
    {
        _ = PilotBridge.LegacyRoot(install);
        using var resolver = new PilotGeneration(AppContext.BaseDirectory);
        Console.WriteLine(new PilotInstallation(install).ResolveBridge(resolver));
        return 0;
    }
    if (args is ["--desktop" or "--desktop-smoke" or "--stop-desktop"])
        return await PilotDesktop.RunAsync(args[0]);
    if (!Console.IsInputRedirected || args.Length != 0) return 2;
    return await TransferSupervisor.RunAsync(background: false);
}
catch (Exception e)
{
    // Never include the descriptor, login secret or profile paths in diagnostics.
    Console.Error.WriteLine($"Pilot supervisor refused startup or adoption ({e.GetType().Name}).");
    return 3;
}
