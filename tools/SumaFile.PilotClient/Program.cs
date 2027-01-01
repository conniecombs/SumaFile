using SimpleFile.Core;

try { WriterModeGate.ProtectProcess(engine: true); }
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

// Test process held on a private stdin pipe so a test can kill a real
// Explorer registration without involving the shell or the installed app.
if (args is ["--explorer-lease", var explorerProfile, var explorerEpoch] && Console.IsInputRedirected)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    try
    {
        if (await Console.In.ReadLineAsync(deadline.Token) != "register") return 2;
        using var route = new ExplorerEngineRoute(AppContext.BaseDirectory, explorerProfile);
        using var build = new PilotGeneration(AppContext.BaseDirectory);
        if (PilotEndpoint.Read(explorerProfile, build.Digest)?.Epoch != explorerEpoch) return 2;
        Console.WriteLine("registered");
        await Console.Out.FlushAsync();
        return await Console.In.ReadLineAsync(deadline.Token) == "close" ? 0 : 2;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

// Explicit offline handoff only. No engine is started and no copy is submitted.
if (args is ["--migrate-queued", var directory, var operationId, var fileName])
{
    if (!Guid.TryParseExact(operationId, "N", out var requested) || requested.ToString("N") != operationId)
        return 2;
    try
    {
        LocalCopyMigration.Upgrade(directory, requested, fileName, point =>
        {
            if (Environment.GetEnvironmentVariable("SUMAFILE_COPY_PILOT_CUT_ID") == operationId &&
                Environment.GetEnvironmentVariable("SUMAFILE_COPY_PILOT_CUT") == point)
                Environment.Exit(86);
        });
        Console.WriteLine($"Prepared unaccepted proposal {operationId}. No copy was started.");
        return 0;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine(error.Message);
        return 1;
    }
}

// A disposable submitter for the process-death tests. It can only attach to an
// existing staged engine and submit an already reserved, isolated queue ticket.
if (args is not [var profile, var operation, var epoch] ||
    !Guid.TryParseExact(operation, "N", out var id) || !Console.IsInputRedirected)
    return 2;

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
var ct = timeout.Token;
try
{
    // The harness releases stdin after assigning this process to its cleanup job.
    if (await Console.In.ReadLineAsync(ct) != "submit") return 2;
    using var owner = LocalCopyPilot.OpenSharedProfile(profile);
    await using var session = await PilotRuntime.ConnectAsync(AppContext.BaseDirectory, profile, ct);
    if (session.Epoch != epoch) return 2;
    var root = Path.GetDirectoryName(profile)!;
    PilotWorkspaceCheckpoint.Save(profile, new WorkspaceLayout
    {
        DualPaneEnabled = true,
        Primary = new() { Path = Path.Combine(root, "input") },
        Secondary = new() { Path = Path.Combine(root, "output") },
    }, [id]);
    var receipt = await LocalCopyPilot.SubmitAsync(session.Client, profile, id, ct);
    return receipt.Status == "completed" ? 0 : 1;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}
