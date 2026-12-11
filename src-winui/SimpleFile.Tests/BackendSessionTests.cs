using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class BackendSessionTests
{
    [Fact]
    public void JobObject_KillsServiceOnCloseWithoutTakingOpenedDocuments()
    {
        Assert.Equal(
            JobObject.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JobObject.JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK,
            JobObject.DefaultLimitFlags);

        using var job = JobObject.Create();
        Assert.NotNull(job);
        var flags = job.TryGetLimitFlags();
        Assert.NotNull(flags);
        Assert.Equal(
            JobObject.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE,
            flags.Value & JobObject.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE);
        Assert.Equal(
            JobObject.JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK,
            flags.Value & JobObject.JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK);
    }

    /// <summary>
    /// The file service's pipe has a name another user on the PC can guess. Created first by them, it was
    /// connected to as the service: the auth token and every path the user browsed went to them, and their
    /// answers came back as the service's. The session refuses a pipe served by any process but the service it
    /// launched. (Where Windows cannot say which process serves it, null, CurrentUserOnly alone guards it.)
    /// </summary>
    [Fact]
    public void ThePipeMustBeServedByTheServiceTheSessionLaunched()
    {
        BackendSession.RequireServer(4321, launchedProcessId: 4321);
        BackendSession.RequireServer(null, launchedProcessId: 4321);

        var refused = Assert.Throws<UnauthorizedAccessException>(() => BackendSession.RequireServer(999, launchedProcessId: 4321));
        Assert.Contains("999", refused.Message);
    }

    [Fact]
    public void TheSessionConnectsToItsOwnUsersPipeAndChecksWhoServesIt()
    {
        var session = File.ReadAllText(FindCoreSource("BackendSession.cs")).ReplaceLineEndings("\n");
        var connect = session[session.IndexOf("_client = await NamedPipeJsonClient.ConnectAsync(", StringComparison.Ordinal)..];
        connect = connect[..connect.IndexOf(".ConfigureAwait(false);", StringComparison.Ordinal)];

        Assert.Contains("PipeOptions.CurrentUserOnly", connect);
        Assert.Contains("RequireServer(", connect);
    }

    [Fact]
    public void JobObject_CreateAndAssignApisAreHardFail()
    {
        // Soft Try* helpers remain for diagnostics; session start must use Create/Assign.
        Assert.NotNull(typeof(JobObject).GetMethod("Create"));
        Assert.NotNull(typeof(JobObject).GetMethod("Assign", [typeof(System.Diagnostics.Process)]));
        Assert.Contains("JobObject.Create()", File.ReadAllText(FindCoreSource("BackendSession.cs")));
        Assert.Contains("_job!.Assign(_service)", File.ReadAllText(FindCoreSource("BackendSession.cs")));
        Assert.DoesNotContain("_job?.TryAssign", File.ReadAllText(FindCoreSource("BackendSession.cs")));
        Assert.DoesNotContain("JobObject.TryCreate()", File.ReadAllText(FindCoreSource("BackendSession.cs")));
    }

    [Fact]
    public async Task StartAsync_CallsHealthAndVersion_WhenServiceIsBuilt()
    {
        if (ServiceLocator.FindServiceExecutable() is null)
        {
            return;
        }

        await using var session = new BackendSession();
        await session.StartAsync();
        Assert.True(session.Health?.Ok);
        Assert.False(string.IsNullOrWhiteSpace(session.AppVersion));
        Assert.Equal("com.simplefile.desktop", session.Handshake?.Identifier);
        Assert.False(string.IsNullOrWhiteSpace(session.HomeDir));
        Assert.NotNull(session.Drives);
        Assert.True(session.Client?.IsConnected);
    }

    [Fact]
    public async Task TypedMvpMethods_WorkAgainstBuiltService()
    {
        if (ServiceLocator.FindServiceExecutable() is null)
        {
            return;
        }

        await using var session = new BackendSession();
        await session.StartAsync();

        var home = await session.GetHomeDirAsync();
        Assert.False(string.IsNullOrWhiteSpace(home));

        var drives = await session.ListDrivesAsync();
        Assert.NotEmpty(drives);

        var chunks = new List<DirectoryListingChunk>();
        var listing = await session.ListDirectoryAsync(Path.GetTempPath(), chunks.Add);
        Assert.False(string.IsNullOrWhiteSpace(listing.Path));
        Assert.NotNull(listing.Entries);
        Assert.Contains(chunks, chunk => chunk.Done);

        await session.ShowMainWindowAsync();

        var hostOwned = await Assert.ThrowsAsync<IpcException>(() => session.SelectDirectoryAsync());
        Assert.True(hostOwned.IsHostOwned);
        Assert.Equal(Protocol.ErrHostOwned, hostOwned.Code);
        Assert.StartsWith(Protocol.PrefixHostOwned, hostOwned.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReconnectAsync_RestartsServiceAfterCrash()
    {
        if (ServiceLocator.FindServiceExecutable() is null)
        {
            return;
        }

        await using var session = new BackendSession();
        await session.StartAsync();
        var firstPipe = session.PipeName;
        var home = await session.GetHomeDirAsync();

        session.KillServiceForTests();
        await WaitUntilAsync(() => session.Client is not { IsConnected: true }, TimeSpan.FromSeconds(5));

        await session.ReconnectAsync();
        Assert.NotEqual(firstPipe, session.PipeName);
        Assert.Equal(1, session.ReconnectCount);
        Assert.True(session.Client?.IsConnected);
        Assert.Equal(home, await session.GetHomeDirAsync());
        Assert.True((await session.HealthAsync()).Ok);
    }

    [Fact]
    public async Task ServiceProcessId_NamesTheRunningServiceAndChangesOnReconnect()
    {
        await using var unstarted = new BackendSession();
        Assert.Null(unstarted.ServiceProcessId);
        if (ServiceLocator.FindServiceExecutable() is null)
        {
            return;
        }

        await using var session = new BackendSession();
        await session.StartAsync();
        var first = session.ServiceProcessId;
        Assert.NotNull(first);
        using (var process = System.Diagnostics.Process.GetProcessById(first.Value))
        {
            Assert.False(process.HasExited);
        }

        session.KillServiceForTests();
        await WaitUntilAsync(() => session.Client is not { IsConnected: true }, TimeSpan.FromSeconds(5));
        await session.ReconnectAsync();
        Assert.NotNull(session.ServiceProcessId);
        Assert.NotEqual(first, session.ServiceProcessId);
    }

    /// <summary>
    /// F34 of the audit of 2026-12-09. Two callers find the file service gone and both ask for a restart. The
    /// second waits while the first restarts it, and must then leave the new service alone: it used to stop it
    /// and start a third, under the requests that had just been sent to the second.
    /// </summary>
    [Fact]
    public void ARestartIsNotDoneAgainForACallerThatSawTheServiceThatIsAlreadyReplaced()
    {
        object dead = new(), fresh = new();

        // The one that was seen dead is still the one there: restart.
        Assert.True(BackendSession.StillNeedsRestart(observed: dead, current: dead, currentConnected: false));
        // Nothing was there, and nothing is: start.
        Assert.True(BackendSession.StillNeedsRestart(observed: null, current: null, currentConnected: false));
        // Another caller has put a working one in its place meanwhile: leave it.
        Assert.False(BackendSession.StillNeedsRestart(observed: dead, current: fresh, currentConnected: true));
        Assert.False(BackendSession.StillNeedsRestart(observed: null, current: fresh, currentConnected: true));
        // The replacement died as well: restart.
        Assert.True(BackendSession.StillNeedsRestart(observed: dead, current: fresh, currentConnected: false));
        // A restart asked for while the service works (the app's own "reconnect") is still a restart.
        Assert.True(BackendSession.StillNeedsRestart(observed: fresh, current: fresh, currentConnected: true));
    }

    [Fact]
    public void BothWaysToARestartGoByTheServiceTheCallerSaw()
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(), "src-winui", "SimpleFile.Core", "BackendSession.cs"));
        var reconnect = source[source.IndexOf("public async Task ReconnectAsync(", StringComparison.Ordinal)..];
        reconnect = reconnect[..reconnect.IndexOf("\n    }", StringComparison.Ordinal)];
        var observed = reconnect.IndexOf("var observed = _client;", StringComparison.Ordinal);
        var locked = reconnect.IndexOf("await _lifecycle.WaitAsync(", StringComparison.Ordinal);
        var decided = reconnect.IndexOf("if (!StillNeedsRestart(observed, _client, _client is { IsConnected: true }))", StringComparison.Ordinal);
        var stopped = reconnect.IndexOf("await StopUnlockedAsync(", StringComparison.Ordinal);
        Assert.True(observed >= 0 && observed < locked, "what the caller saw is noted before it waits its turn");
        Assert.True(decided > locked && decided < stopped, "and looked at again, in its turn, before anything is stopped");
        // A request that finds no client restarts through the same method, not past it.
        Assert.Contains("await ReconnectAsync(cancellationToken).ConfigureAwait(false);", source);
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Cargo.toml")) && Directory.Exists(Path.Combine(dir.FullName, "src-winui")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("No folder above " + AppContext.BaseDirectory + " holds both Cargo.toml and src-winui.");
    }

    [Fact]
    public async Task UseClient_ReconnectsOnDemandAfterCrash()
    {
        if (ServiceLocator.FindServiceExecutable() is null)
        {
            return;
        }

        await using var session = new BackendSession();
        await session.StartAsync();
        session.KillServiceForTests();
        await WaitUntilAsync(() => session.Client is not { IsConnected: true }, TimeSpan.FromSeconds(5));

        var home = await session.GetHomeDirAsync();
        Assert.False(string.IsNullOrWhiteSpace(home));
        Assert.True(session.ReconnectCount >= 1);
        Assert.True(session.Client?.IsConnected);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.True(condition(), "Timed out waiting for IPC disconnect.");
    }

    private static string FindCoreSource(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "SimpleFile.Core", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate SimpleFile.Core/{fileName}.");
    }
}
