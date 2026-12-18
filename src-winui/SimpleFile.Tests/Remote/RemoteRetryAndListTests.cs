using SumaFile.Remote.Model;
using Xunit;

namespace SimpleFile.Tests.Remote;

/// <summary>
/// What the remote manager does after a transfer or a delete went only part of the way, and that it opens the
/// folder the server listed and not a name like it.
/// </summary>
public sealed class RemoteRetryAndListTests
{
    private static FakeRemoteBackend Backend() => new([new RemoteProfile { Id = "test" }])
    {
        Session = new RemoteSession { SessionId = "session", ProfileId = "test", RootPath = "/" },
        Listing = new RemoteDirectoryListing { Path = "/" },
    };

    private static async Task<RemoteManagerViewModel> ConnectedAsync(FakeRemoteBackend backend)
    {
        var vm = new RemoteManagerViewModel(backend, backend);
        await vm.LoadProfilesAsync();
        await vm.ConnectSelectedProfileAsync();
        return vm;
    }

    /// <summary>
    /// A folder with one failed file is retried whole. The retry names the files that did arrive, so the
    /// backend does not meet them as conflicts; a new transfer names none.
    /// </summary>
    [Fact]
    public async Task ARetryNamesTheFilesTheEarlierTryBrought_AndANewTransferNamesNone()
    {
        var backend = Backend();
        backend.TransferHandler = sources => Task.FromResult(new RemoteTransferOutcome
        {
            RetrySources = [sources[0]],
            Items =
            [
                new RemoteTransferItem { Source = @"C:\album\a.jpg", Destination = "/album/a (1).jpg", Status = "completed", Bytes = 123, Modified = "v1" },
                new RemoteTransferItem { Source = @"C:\album\sub", Destination = "/album/sub", IsDir = true, Status = "completed" },
                new RemoteTransferItem { Source = @"C:\album\b.jpg", Destination = "/album", Status = "failed", Error = "Network interrupted" },
            ],
        });
        var vm = await ConnectedAsync(backend);
        var album = new RemoteFileEntry { Path = @"C:\album", Name = "album", IsDir = true };

        await vm.UploadLocalEntriesToRemoteAsync([album]);
        Assert.Empty(backend.LastTransfer!.FinishedFiles);

        await vm.RetryTransfersAsync();
        Assert.Equal([@"C:\album"], backend.LastTransfer!.Sources);
        var receipt = Assert.Single(backend.LastTransfer!.FinishedFiles);
        Assert.Equal(@"C:\album\a.jpg", receipt.Key);
        Assert.Equal(new FinishedFile("/album/a (1).jpg", 123, "v1"), receipt.Value);

        await vm.UploadLocalEntriesToRemoteAsync([album]);
        Assert.Empty(backend.LastTransfer!.FinishedFiles);
    }

    [Fact]
    public async Task FailedReceiptReleasesBusyStateButCannotReplayTheWholeSelection()
    {
        var backend = Backend();
        backend.TransferHandler = _ => throw new InvalidDataException("Incomplete transfer receipt");
        var vm = await ConnectedAsync(backend);
        var album = new RemoteFileEntry { Path = @"C:\album", Name = "album", IsDir = true };
        await Assert.ThrowsAsync<InvalidDataException>(() => vm.UploadLocalEntriesToRemoteAsync([album]));
        Assert.False(vm.IsBusy);
        Assert.False(vm.CanRetryTransfers);
        Assert.Contains("Check the originals", vm.StatusText);
        backend.TransferHandler = _ => throw new InvalidOperationException("A transfer was replayed");
        await vm.RetryTransfersAsync();
        Assert.False(vm.IsBusy);
        Assert.False(vm.CanRetryTransfers);
    }

    [Fact]
    public async Task UncertainPublicationWinsOverCancellationAndAnOfferedRetry()
    {
        var backend = Backend();
        backend.TransferHandler = paths => Task.FromResult(new RemoteTransferOutcome
        {
            Cancelled = true, RetrySources = paths.ToArray(),
            Items = [new() { Source = paths[0], Destination = "/a", Status = "failed", Error = "UNCERTAIN_DESTINATION: reply lost" }],
        });
        var vm = await ConnectedAsync(backend);
        await vm.UploadLocalFilesAsync([@"C:\a"]);
        Assert.False(vm.CanRetryTransfers);
        Assert.Contains("Check the originals", vm.TransferProgressText);
        Assert.DoesNotContain("Review destination", vm.TransferProgressText);
        Assert.Single(vm.Transfers);
    }

    [Fact]
    public async Task AnUncertainDownloadNamesTheFolderWithoutSendingTheUserToAReviewLock()
    {
        var backend = Backend();
        backend.TransferHandler = paths => Task.FromResult(new RemoteTransferOutcome
        {
            RetrySources = paths.ToArray(),
            Items =
            [
                new() { Source = paths[0], Status = "uncertain" },
                new() { Source = paths[1], Status = "completed" },
            ],
        });
        var vm = await ConnectedAsync(backend);
        const string destination = @"R:\test\photos";
        await vm.DownloadRemoteEntriesAsync([new() { Path = "/a.jpg" }, new() { Path = "/b.jpg" }], destination);
        Assert.False(vm.CanRetryTransfers);
        Assert.Contains("Completed 1", vm.TransferProgressText);
        Assert.Contains("Compare the remote originals", vm.TransferProgressText);
        Assert.DoesNotContain("Review destination", vm.TransferProgressText);
        Assert.Contains(destination, vm.TransferProgressText);
    }

    /// <summary>
    /// A delete that stops part-way has deleted what came before the failure. The list is read again, so the
    /// rows that are gone do not stay on screen, and the failure still reaches the caller.
    /// </summary>
    [Fact]
    public async Task ADeleteThatFailsPartWayReadsTheFolderAgain()
    {
        var backend = Backend();
        RemoteFileEntry[] onServer =
        [
            new RemoteFileEntry { Path = "/a.txt", Name = "a.txt" },
            new RemoteFileEntry { Path = "/full", Name = "full", IsDir = true },
        ];
        backend.ListHandler = (path, _) => Task.FromResult(new RemoteDirectoryListing { Path = path, Entries = [.. onServer] });
        var vm = await ConnectedAsync(backend);
        Assert.Equal(2, vm.RemoteEntries.Count);
        // The server deletes the file, then refuses the folder that is not empty.
        onServer = [onServer[1]];
        backend.DeleteHandler = _ => throw new InvalidOperationException("Directory not empty: /full");

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => vm.DeleteRemoteEntriesAsync([.. vm.RemoteEntries]));

        Assert.Equal("Directory not empty: /full", error.Message);
        Assert.Equal(["/full"], vm.RemoteEntries.Select(entry => entry.Path));
    }

    /// <summary>
    /// A server may hold "report " beside "report". The folder that is opened is the one listed, to the
    /// character, and it stays the current folder for what is done next.
    /// </summary>
    [Fact]
    public async Task AListedFolderWhoseNameEndsInASpaceIsOpenedUnderThatName()
    {
        var backend = Backend();
        backend.ListHandler = (path, _) => Task.FromResult(new RemoteDirectoryListing { Path = path });
        var vm = await ConnectedAsync(backend);
        var listed = new List<string>();
        backend.ListHandler = (path, _) =>
        {
            listed.Add(path);
            return Task.FromResult(new RemoteDirectoryListing { Path = path });
        };

        await vm.NavigateRemoteEntryAsync(new RemoteFileEntry { Path = "/in/report ", Name = "report ", IsDir = true });

        Assert.Equal(["/in/report "], listed);
        Assert.Equal("/in/report ", vm.RemotePath);
    }

    [Theory]
    [InlineData("", "/")]
    [InlineData("   ", "/")]
    [InlineData("in/report", "/in/report")]
    public async Task AnEmptyOrRelativePathStillBecomesAnAbsoluteOne(string asked, string opened)
    {
        var backend = Backend();
        var listed = new List<string>();
        var vm = await ConnectedAsync(backend);
        backend.ListHandler = (path, _) =>
        {
            listed.Add(path);
            return Task.FromResult(new RemoteDirectoryListing { Path = path });
        };

        await vm.NavigateRemotePathAsync(asked);

        Assert.Equal([opened], listed);
    }

    /// <summary>
    /// A finished transfer adds one row for each item to the history, newest first. They are put in together:
    /// put in one by one at the top, ten thousand rows moved fifty million places. And the history ends: it
    /// kept every row of every transfer of the session.
    /// </summary>
    [Fact]
    public async Task AFinishedTransfersRowsGoInNewestFirst_AndTheHistoryIsCapped()
    {
        var backend = Backend();
        var count = 3;
        backend.TransferHandler = sources => Task.FromResult(new RemoteTransferOutcome
        {
            Items = [.. Enumerable.Range(0, count).Select(index => new RemoteTransferItem
            {
                Source = $@"C:\up\{index}.bin", Destination = $"/up/{index}.bin", Status = "completed",
            })],
        });
        var vm = await ConnectedAsync(backend);
        var folder = new RemoteFileEntry { Path = @"C:\up", Name = "up", IsDir = true };

        await vm.UploadLocalEntriesToRemoteAsync([folder]);
        Assert.Equal(["/up/2.bin", "/up/1.bin", "/up/0.bin"], vm.Transfers.Select(record => record.RemotePath));

        // The next transfer's rows come before those.
        count = 2;
        await vm.UploadLocalEntriesToRemoteAsync([folder]);
        Assert.Equal(
            ["/up/1.bin", "/up/0.bin", "/up/2.bin", "/up/1.bin", "/up/0.bin"],
            vm.Transfers.Select(record => record.RemotePath));

        count = RemoteManagerViewModel.TransferHistoryLimit + 500;
        await vm.UploadLocalEntriesToRemoteAsync([folder]);
        Assert.Equal(RemoteManagerViewModel.TransferHistoryLimit, vm.Transfers.Count);
        Assert.Equal($"/up/{count - 1}.bin", vm.Transfers[0].RemotePath);
    }
}
