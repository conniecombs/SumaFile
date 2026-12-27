using System.ComponentModel;
using System.Net;
using SimpleFile.Core;

// No socket handler or user-supplied origin. Map only the transport's
// canonical object requests to plain files under one pinned test folder.
internal sealed class PilotOfflineFeed : HttpMessageHandler
{
    private static readonly Uri Origin = new("https://settings.invalid/");
    private readonly string _directory;
    private readonly IDisposable _pin;
    private readonly FileStream _lease;

    private PilotOfflineFeed(string root)
    {
        _directory = Path.Combine(PilotPreparation.Parent(root), PilotPreparation.DirectoryName);
        _pin = FileRevision.HoldCopyFolder(_directory, exactLeaf: true);
        try
        {
            _lease = FileRevision.OpenExclusivePilotFile(Path.Combine(_directory, PilotPreparation.Lease));
            if (_lease.Length != 0 || !FileRevision.IsPlainInventoryFile(_lease.SafeFileHandle))
            {
                _lease.Dispose();
                throw new InvalidDataException("Invalid feed lease.");
            }
        }
        catch { _pin.Dispose(); throw; }
    }

    internal static async Task<PilotFeedTransport> OpenAsync(string root, CancellationToken ct)
    {
        // A short status read in a reopened window can temporarily deny
        // exclusive access. Only retry that specific sharing violation.
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return new(Origin, new PilotOfflineFeed(root)); }
            catch (IOException error) when (attempt < 5 && error.InnerException is Win32Exception { NativeErrorCode: 32 })
            {
                await Task.Delay(20, ct);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _lease.Dispose();
            _pin.Dispose();
        }
        base.Dispose(disposing);
    }

    private static string Leaf(Uri address)
    {
        if (address.GetLeftPart(UriPartial.Authority) != Origin.GetLeftPart(UriPartial.Authority) ||
            address.Query.Length != 0 || address.Fragment.Length != 0) throw new InvalidDataException();
        return address.AbsolutePath.Split('/') switch
        {
            ["", "v1", "manifest.json" or "manifest.sig"] => Path.GetFileName(address.AbsolutePath),
            ["", "v1", "objects", var digest] when PilotInventory.IsDigest(digest) => digest + ".bin",
            ["", "v1", "bundles", var index] when Path.GetExtension(index) is ".json" or ".sig" &&
                PilotInventory.IsDigest(Path.GetFileNameWithoutExtension(index)) => index,
            _ => throw new InvalidDataException("Unexpected offline feed request."),
        };
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method != HttpMethod.Get || request.RequestUri is not { } uri) throw new InvalidDataException();
        var path = Path.Combine(_directory, Leaf(uri));
        for (var retry = 0; ; retry++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var file = FileRevision.OpenOrdinaryFile(path);
                try
                {
                    if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle)) throw new InvalidDataException();
                    // The existing transport enforces per-request size limits,
                    // exact bytes consumed, publisher signatures and hashes.
                    return new(HttpStatusCode.OK) { Content = new StreamContent(file) };
                }
                catch { file.Dispose(); throw; }
            }
            catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 2 })
            {
                return new(HttpStatusCode.NotFound);
            }
            catch (IOException error) when (retry < 200 && error.InnerException is Win32Exception { NativeErrorCode: 32 })
            {
                // An in-progress publisher may still own the test file.
                await Task.Delay(50, ct);
            }
        }
    }

    internal static async Task PrepareAsync(PilotGeneration build, PilotPreparation request, CancellationToken ct)
    {
        var parent = PilotPreparation.Parent(request.Root);
        using var pin = FileRevision.HoldCopyFolder(parent, exactLeaf: true);
        using var feed = await OpenAsync(request.Root, ct);
        var installation = new PilotInstallation(request.Root);
        void RequireCurrent()
        {
            if (build.Digest != request.Runtime || PilotPreparation.Capture(request.Root, installation.Read()) != request)
                throw new InvalidOperationException("The installation changed. Refresh the update.");
        }
        RequireCurrent();
        // A detached worker cannot rely on the UI knowing transfer state.
        // Always take the paced lane while preparing from this source.
        var staged = await installation.StageBundleFeedAsync(build, feed, request.IncludeData, ct, () => true);
        RequireCurrent();
        var report = new PilotPreparationReport(request, staged.Release, staged.Kind,
            staged.DownloadedBytes, staged.ReusedBytes);
        report.Publish(Path.Combine(parent, PilotPreparation.Prepared));
    }
}
