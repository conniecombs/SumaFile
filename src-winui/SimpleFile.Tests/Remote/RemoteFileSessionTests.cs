using SimpleFile.PluginSdk;
using SumaFile.Remote.Model;
using Xunit;

namespace SimpleFile.Tests.Remote;

public sealed class RemoteFileSessionTests
{
    private static readonly RemoteProfile Profile = new()
    {
        Name = "Archive", Protocol = "sftp", Host = "example.invalid", Id = "archive", RootPath = "/pictures",
    };

    private static FakeRemoteBackend Backend() => new([Profile])
    {
        Session = new() { SessionId = "first", ProfileId = Profile.Id, RootPath = Profile.RootPath },
        Listing = new()
        {
            Path = "/pictures", Parent = "/",
            Entries = [new() { Name = "A", Path = "/pictures/A" }, new() { Name = "a", Path = "/pictures/a" }],
        },
    };

    private static Task<RemoteFileSession?> Connect(FakeRemoteBackend backend) =>
        RemoteFileSession.ConnectAsync(backend, Profile, null, _ => throw new InvalidOperationException("Unexpected trust prompt"), default);

    [Fact]
    public async Task ReusesInitialListingAndReleasesOnce()
    {
        var backend = Backend();
        var session = (await Connect(backend))!;
        Assert.Equal("SFTP", session.Protocol);
        Assert.False(session.Insecure);
        var folder = await session.ListAsync(session.StartPath, default);
        Assert.Equal("/", folder.Parent);
        Assert.Equal(2, folder.Items.Count);
        Assert.Single(backend.ListedPaths);
        await session.ListAsync(session.StartPath, default);
        Assert.Equal(2, backend.ListedPaths.Count);
        await session.CreateFolderAsync(folder.Path, "Testing", default);
        Assert.Equal(("first", folder.Path, "Testing"), backend.CreatedDirectory);
        await session.RenameAsync("/pictures/A", "B", default);
        Assert.Equal(("first", "/pictures/A", "B"), backend.RenamedEntry);
        await session.DisposeAsync();
        await session.DisposeAsync();
        Assert.Single(backend.DisconnectAttempts);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.ListAsync(session.StartPath, default));
    }

    [Fact]
    public async Task OneTimeSecretSurvivesHostKeyConfirmationButIsNeverSaved()
    {
        var backend = Backend();
        backend.ConnectFailures.Enqueue(RemoteManagerViewModel.UntrustedFingerprintPrefix + ": sha256:test");
        await using var session = await RemoteFileSession.ConnectAsync(backend, Profile, "once",
            prompt => Task.FromResult(prompt.UntrustedFingerprint), default);
        Assert.NotNull(session);
        Assert.Equal("sha256:test", backend.SavedProfile!.TrustedHostFingerprint);
        Assert.Null(backend.SavedSecret);
        Assert.Equal("once", backend.ConnectedSecret);
        Assert.Equal(2, backend.ConnectCalls);
    }

    [Fact]
    public async Task ConnectionRefusesUnapprovedFingerprintAndCleansUpFailedListing()
    {
        var backend = Backend();
        backend.ConnectFailures.Enqueue(RemoteManagerViewModel.FingerprintMismatchPrefix + ". Expected abc, got def");
        Assert.Null(await RemoteFileSession.ConnectAsync(backend, Profile, null, _ => Task.FromResult<string?>(null), default));
        Assert.Null(backend.SavedProfile);
        Assert.Equal(1, backend.ConnectCalls);
        backend.ListHandler = (_, _) => throw new IOException("Path denied");
        await Assert.ThrowsAsync<IOException>(() => Connect(backend));
        Assert.Equal("first", backend.DisconnectedSessionId);
    }

    [Fact]
    public async Task AProviderPaneCannotRepeatAWriteWithAnUncertainOutcome()
    {
        var backend = Backend();
        await using var session = (await Connect(backend))!;
        var request = new PluginFileTransfer(true, [@"C:\a"], "/pictures", PluginFileConflict.Replace);
        var progress = new Progress<PluginFileProgress>();
        backend.TransferHandler = _ => throw new IOException("UNCERTAIN_DESTINATION: response lost");
        var result = await session.TransferAsync(request, progress, default);
        Assert.False(result.CanRetry);
        Assert.Equal(1, result.Failed);
        Assert.Contains("Check the originals", result.Problem);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.TransferAsync(request with { Retry = true }, progress, default));
    }

    [Fact]
    public async Task RetryKeepsCaseSensitivePathsAndExactPublishedNames()
    {
        var backend = Backend();
        await using var session = (await Connect(backend))!;
        var request = new PluginFileTransfer(false, ["/pictures/A", "/pictures/a"], @"R:\target", PluginFileConflict.KeepBoth);
        var progress = new Progress<PluginFileProgress>();
        backend.TransferHandler = _ => Task.FromResult(new RemoteTransferOutcome
        {
            RetrySources = ["/pictures/a"],
            Items = [
                new() { Source = "/pictures/A", Destination = @"R:\target\A (1)", Status = "completed", Bytes = 15 },
                new() { Source = "/pictures/a", Status = "failed", Error = "busy" },
            ],
        });
        var result = await session.TransferAsync(request, progress, default);
        Assert.Equal(2, backend.LastTransferSources.Length);
        Assert.Equal("keep-both", backend.LastConflictAction);
        Assert.Equal(new PluginFileResult(1, 0, 1, false, true, "busy"), result);
        await Assert.ThrowsAsync<InvalidOperationException>(() => session.TransferAsync(
            request with { Retry = true, Destination = @"R:\elsewhere" }, progress, default));
        backend.TransferHandler = null;
        var retry = await session.TransferAsync(request with { Retry = true }, progress, default);
        Assert.Equal("/pictures/a", Assert.Single(backend.LastTransferSources));
        Assert.Equal(@"R:\target\A (1)", backend.LastTransfer!.FinishedFiles["/pictures/A"].Destination);
        Assert.False(retry.CanRetry);
        Assert.Equal(1, retry.Completed);
    }
}
