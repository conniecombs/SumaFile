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

        var refused = Assert.Throws<BackendSession.ServiceIdentityException>(() => BackendSession.RequireServer(999, launchedProcessId: 4321));
        Assert.IsAssignableFrom<UnauthorizedAccessException>(refused);
        var failure = StartupFailure.Describe(refused, serviceStarted: false);
        Assert.Equal(StartupFailure.Describe(new IpcException(Protocol.ErrHandshake, ""), serviceStarted: false).Advice,
            failure.Advice);
        Assert.DoesNotContain("999", failure.Title + failure.Advice);
        Assert.Contains("999", refused.Message);
    }

    [Fact]
    public void TheSessionConnectsToItsOwnUsersPipeAndChecksWhoServesIt()
    {
        var session = File.ReadAllText(FindCoreSource("BackendSession.cs")).ReplaceLineEndings("\n");
        var connect = session[session.IndexOf("var candidate = await NamedPipeJsonClient.ConnectAsync(", StringComparison.Ordinal)..];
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

        Assert.NotEmpty(await session.ListDrivesLightAsync());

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

    // A full refresh can contact every mapped share. Allow offline runs to
    // skip only that probe while retaining the rest of the service checks.
    [Fact]
    [Trait("Category", "FullDriveProbe")]
    public async Task FullDriveRefresh_ListsDrivesAgainstBuiltService()
    {
        if (ServiceLocator.FindServiceExecutable() is null)
        {
            return;
        }

        await using var session = new BackendSession();
        await session.StartAsync();
        Assert.NotEmpty(await session.ListDrivesAsync());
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

        await CrashAndWaitForDisconnectAsync(session);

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

        await CrashAndWaitForDisconnectAsync(session);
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
    public async Task ARestartNobodyAnnouncedStillSaysTheClientChanged()
    {
        if (ServiceLocator.FindServiceExecutable() is null) return;

        await using var session = new BackendSession();
        var changes = 0;
        session.ClientChanged += (_, _) => Interlocked.Increment(ref changes);
        await session.StartAsync();
        Assert.Equal(0, changes);
        var first = session.Client;
        await CrashAndWaitForDisconnectAsync(session);

        // No RecoverAsync from a window. The request restarts the disconnected service itself.
        Assert.True((await session.HealthAsync()).Ok);
        Assert.Equal(1, session.ReconnectCount);

        Assert.NotSame(first, session.Client);
        Assert.Equal(1, Volatile.Read(ref changes));
        await session.ReconnectAsync();
        Assert.Equal(2, Volatile.Read(ref changes));
    }

    [Fact]
    public async Task DelayedDisconnectJoinsTheReplacementInsteadOfRestartingIt()
    {
        if (ServiceLocator.FindServiceExecutable() is null) return;

        await using var session = new BackendSession();
        await session.StartAsync();
        var first = session.Client;
        var callback = await CrashAndWaitForDisconnectAsync(session);

        // Let on-demand users get the new client before the UI dispatches the notification.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => session.HealthAsync()));
        var replacement = session.Client;
        Assert.NotSame(first, replacement);
        var running = session.GetHomeDirAsync();
        await session.RecoverAsync(callback.FailedClient);
        Assert.Same(replacement, session.Client);
        Assert.Equal(1, session.ReconnectCount);
        Assert.Equal(session.HomeDir, await running);
        // An explicit restart still works on a live service.
        await session.ReconnectAsync();
        Assert.Equal(2, session.ReconnectCount);
        Assert.NotSame(replacement, session.Client);
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("Protocol version")]
    [InlineData("methods")]
    [InlineData("Binary frame version")]
    [InlineData("application versions")]
    [InlineData("health")]
    public async Task MixedPackageStopsBeforeOpeningViewsOrRecoveringJobs(string reason)
    {
        var (server, candidate) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var session = new BackendSession();
        var initializing = session.InitializeClientAsync(candidate, "token",
            new StartupTimer("test", (_, _, _, _, _) => { }), CancellationToken.None);
        var request = await server.ReadRequestAsync();
        await server.SendResultAsync(request.Id, new HandshakeResult
        {
            Identifier = reason == "identity" ? "" : Protocol.Identifier,
            ProtocolVersion = reason == "Protocol version" ? -1 : Protocol.Version,
            AppVersion = reason == "application versions" ? "0.0.1" : Protocol.HostVersion,
            MethodCount = reason == "methods" ? Protocol.DomainMethodCount - 1 : Protocol.DomainMethodCount,
            BinaryHotFrames = true,
            BinaryFrameVersion = reason == "Binary frame version" ? -1 : Protocol.BinaryFrameVersion,
        });
        if (reason == "health")
        {
            var health = await server.ReadRequestAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await server.SendResultAsync(health.Id, new HealthResult { Ok = false, ProtocolVersion = Protocol.Version });
        }
        var error = await Assert.ThrowsAsync<IpcException>(() => initializing.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(IpcErrorKind.Handshake, error.Kind);
        Assert.Contains(reason, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Null(session.Client);
        Assert.Null(session.Handshake);
        Assert.False(candidate.IsConnected);
    }

    [Fact]
    public async Task FailedHandshakeNeverPublishesTheCandidate()
    {
        var (server, candidate) = await FakeIpcServer.ConnectAsync();
        await using var serverLifetime = server;
        await using var session = new BackendSession();
        var initializing = session.InitializeClientAsync(candidate, "token",
            new StartupTimer("test", (_, _, _, _, _) => { }), CancellationToken.None);
        var handshake = await server.ReadRequestAsync();
        Assert.Null(session.Client);
        await server.SendErrorAsync(handshake.Id, Protocol.ErrHandshake, "Rejected handshake");
        await Assert.ThrowsAsync<IpcException>(() => initializing.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Null(session.Client);
        Assert.False(candidate.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServiceExitsWhileTheParentIsStillAlive(bool pipeEof)
    {
        if (ServiceLocator.FindServiceExecutable() is null) return;
        var session = new BackendSession();
        await session.StartAsync();
        if (pipeEof) await session.Client!.DisposeAsync();
        await session.DisposeAsync();
        Assert.Equal(0, session.ExitTimeoutCount);
        Assert.Equal(1, session.GracefulExitCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServiceStopsIfItsParentExitsBeforeOrAfterConnection(bool connect)
    {
        var service = ServiceLocator.FindServiceExecutable();
        if (service is null || !OperatingSystem.IsWindows()) return;
        using var parent = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/d /q")
        {
            RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true,
        })!;
        var name = "SumaFile.Test." + Guid.NewGuid().ToString("N");
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(service,
            $"--pipe-name {name} --parent-pid {parent.Id}")
        {
            RedirectStandardInput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        })!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            child.StandardInput.WriteLine("test-token");
            child.StandardInput.Close();
            while (true)
            {
                var line = await child.StandardError.ReadLineAsync(deadline.Token);
                Assert.NotNull(line);
                if (line.Contains("pipe-ready", StringComparison.Ordinal)) break;
            }
            await using var client = connect
                ? await NamedPipeJsonClient.ConnectAsync(name, TimeSpan.FromSeconds(5), deadline.Token)
                : null;
            if (client is not null) await client.HandshakeAsync("test-token", deadline.Token);
            parent.StandardInput.Close();
            await parent.WaitForExitAsync(deadline.Token);
            await child.WaitForExitAsync(deadline.Token);
            Assert.Equal(0, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            if (!parent.HasExited) parent.Kill();
        }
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
        await CrashAndWaitForDisconnectAsync(session);

        var home = await session.GetHomeDirAsync();
        Assert.False(string.IsNullOrWhiteSpace(home));
        Assert.True(session.ReconnectCount >= 1);
        Assert.True(session.Client?.IsConnected);
    }

    private static async Task<BackendDisconnectedEventArgs> CrashAndWaitForDisconnectAsync(BackendSession session)
    {
        // Process exit can precede the pipe reader observing EOF. Subscribe before the kill
        // so even an immediate disconnect belongs to this client.
        var client = Assert.IsAssignableFrom<ISimpleFileIpc>(session.Client);
        var disconnected = new TaskCompletionSource<BackendDisconnectedEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnDisconnect(object? sender, BackendDisconnectedEventArgs failure) => disconnected.TrySetResult(failure);

        session.Disconnected += OnDisconnect;
        try
        {
            session.KillServiceForTests();
            var failure = await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(client, failure.FailedClient);
            Assert.False(client.IsConnected);
            return failure;
        }
        finally
        {
            session.Disconnected -= OnDisconnect;
        }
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
