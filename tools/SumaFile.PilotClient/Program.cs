using SimpleFile.Core;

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
