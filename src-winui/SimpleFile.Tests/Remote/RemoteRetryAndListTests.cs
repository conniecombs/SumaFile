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
                new RemoteTransferItem { Source = @"C:\album\a.jpg", Destination = "/album/a.jpg", Status = "completed" },
                new RemoteTransferItem { Source = @"C:\album\sub", Destination = "/album/sub", IsDir = true, Status = "completed" },
                new RemoteTransferItem { Source = @"C:\album\b.jpg", Destination = "/album", Status = "failed", Error = "Network interrupted" },
            ],
        });
        var vm = await ConnectedAsync(backend);
        var album = new RemoteFileEntry { Path = @"C:\album", Name = "album", IsDir = true };

        await vm.UploadLocalEntriesToRemoteAsync([album]);
        Assert.Empty(backend.LastTransfer!.FinishedSources);

        await vm.RetryTransfersAsync();
        Assert.Equal([@"C:\album"], backend.LastTransfer!.Sources);
        Assert.Equal([@"C:\album\a.jpg"], backend.LastTransfer!.FinishedSources);

        await vm.UploadLocalEntriesToRemoteAsync([album]);
        Assert.Empty(backend.LastTransfer!.FinishedSources);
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
}
