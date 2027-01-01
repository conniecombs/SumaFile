using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class WorkspaceConnectionTests
{
    private const string Input = @"D:\inputs";
    private const string Nested = Input + @"\more";
    private const string Output = @"D:\outputs";

    private sealed class Pin(string path) : IDisposable
    {
        public string Path { get; } = path;
        public int Releases { get; private set; }
        public void Dispose() => Releases++;
    }

    private sealed class Folders : IDisposable
    {
        public readonly FakeExplorerBackend Backend = new();
        public readonly ConfigurableIpc Client = new();
        public readonly Service Service;
        public readonly ExplorerFolderSession Session;
        public readonly ExplorerWorkspace Workspace;
        public readonly List<Pin> Pins = [];
        public bool RejectOutput;

        public Folders()
        {
            Service = new(Client);
            foreach (var path in new[] { Input, Nested, Output })
                Backend.Listings.Add(path, new() { Path = path, Entries = [] });
            var layout = new WorkspaceLayout
            {
                DualPaneEnabled = true, Primary = new() { Path = Input }, Secondary = new() { Path = Output },
            };
            Workspace = new(Backend) { InitialWindowLayout = layout };
            Session = new(Workspace, layout, path =>
            {
                if (path == Output && RejectOutput) throw new IOException("Drive unavailable.");
                var pin = new Pin(path);
                Pins.Add(pin);
                return pin;
            }, _ => { });
        }

        public Task OpenAsync() => Session.OpenAsync(Service, new FileOperationService(Client), Client, action => action());
        public void Dispose() => Session.Dispose();
    }

    [Fact]
    public async Task OpeningAFailedPairReleasesTheFirstFolderWithoutFallingBackToHome()
    {
        using var f = new Folders { RejectOutput = true };
        await Assert.ThrowsAsync<IOException>(f.OpenAsync);
        Assert.True(f.Session.Closed);
        Assert.False(f.Session.CanReview());
        Assert.Equal(1, Assert.Single(f.Pins).Releases);
        Assert.Equal(0, f.Backend.GetHomeDirCalls + f.Backend.ListDirectoryCalls);
    }

    [Fact]
    public async Task ReviewExpiresOnClientReplacementAndRoundTripNavigation()
    {
        using var f = new Folders();
        await f.OpenAsync();
        var current = f.Session.CaptureReview();
        Assert.True(current());
        f.Service.Replace(new());
        Assert.False(current());
        current = f.Session.CaptureReview();
        Assert.True(current());
        await f.Session.NavigateAsync(PaneId.Primary, Output);
        await f.Session.NavigateAsync(PaneId.Primary, Input + @"\..\outputs");
        Assert.True(current());
        Assert.Equal(2, f.Pins.Count);
        await f.Session.NavigateAsync(PaneId.Primary, Nested);
        Assert.Equal(Nested, f.Workspace.Primary.Path);
        Assert.Equal(Nested, f.Pins[2].Path);
        Assert.Equal([1, 0, 0], f.Pins.Select(pin => pin.Releases));
        await f.Session.NavigateAsync(PaneId.Primary, Input);
        Assert.Equal(Input, f.Workspace.Primary.Path);
        Assert.False(current());
        Assert.True(f.Session.CanReview());
        f.Session.Dispose();
        Assert.False(f.Session.CanReview());
        Assert.All(f.Pins, pin => Assert.Equal(1, pin.Releases));
    }

    [Fact]
    public async Task ClosingDuringNavigationReleasesTheInFlightPinAndNeverReopensTheSession()
    {
        using var f = new Folders();
        await f.OpenAsync();
        var listing = new TaskCompletionSource<DirectoryListing>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Backend.ListDirectoryHandler = (path, _) =>
        {
            Assert.Equal(Nested, path);
            started.SetResult();
            return listing.Task;
        };
        var navigation = f.Session.NavigateAsync(PaneId.Primary, Nested);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(f.Session.Navigating);
        Assert.False(f.Session.CanReview());
        f.Session.Dispose();
        listing.SetResult(f.Backend.Listings[Nested]);
        await navigation;
        Assert.False(f.Session.Navigating || f.Session.Connected);
        Assert.Equal(3, f.Pins.Count);
        Assert.All(f.Pins, pin => Assert.Equal(1, pin.Releases));
        await Assert.ThrowsAsync<ObjectDisposedException>(f.OpenAsync);
    }
}
