using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class LocalCopyPilotTests
{
    private sealed partial class ManagedSetup
    {
        // Enrollment already staged sequences 1 and 2. Offer 3 without staging it locally.
        internal FeedHandler OfferUpdate() => new(Path.Combine(Build.Root, "trial-source"), _key,
            JsonSerializer.Deserialize<PilotInventoryManifest>(Candidate.Manifest)! with { Sequence = 3 });

        internal byte[] SelectionBytes() => File.ReadAllBytes(Path.Combine(Root, "selection.bin"));
        internal byte[] SelectionWithoutFeed() => JsonSerializer.SerializeToUtf8Bytes(Install.Read() with { Feed = null });
        internal string[] GenerationNames() => Directory.GetFileSystemEntries(Path.Combine(Root, "generations"))
            .Select(path => Path.GetFileName(path)!).Order(StringComparer.Ordinal).ToArray();
    }

    // The fixture signs its own inventory and serves only those local files by hash.
    private sealed class FeedHandler(string source, ECDsa signer, PilotInventoryManifest initial) : HttpMessageHandler
    {
        internal PilotInventoryManifest Offer { get; set; } = initial;
        internal bool BadSignature { get; set; }
        internal Func<string, byte[]>? BundleResponse { get; set; }
        internal List<string> Requested { get; } = [];
        internal long ResponseBytes { get; private set; }
        internal Action? OnManifest { get; set; }
        internal Func<Task>? BeforeSignature { get; set; }
        internal Func<byte[], Task<byte[]>>? OnSecondObject { get; set; }
        internal PilotFeedTransport Open() => new(new Uri("https://updates.invalid/"), this);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            byte[] bytes;
            switch (path)
            {
                case "/v1/manifest.json":
                    OnManifest?.Invoke();
                    bytes = JsonSerializer.SerializeToUtf8Bytes(Offer);
                    break;
                case "/v1/manifest.sig":
                    if (BeforeSignature is not null) await BeforeSignature();
                    bytes = signer.SignData(JsonSerializer.SerializeToUtf8Bytes(Offer), HashAlgorithmName.SHA256);
                    if (BadSignature) bytes[0] ^= 1;
                    break;
                case var _ when BundleResponse is not null:
                    bytes = BundleResponse(path);
                    break;
                default:
                    var file = Offer.Files.First(entry => path == "/v1/objects/" + entry.Sha256);
                    Requested.Add(file.Path);
                    bytes = await File.ReadAllBytesAsync(Path.Combine(source, file.Path), ct);
                    if (Requested.Count == 2 && OnSecondObject is not null) bytes = await OnSecondObject(bytes);
                    break;
            }
            ResponseBytes += bytes.Length;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ManagedTransactionFeedStagesBeforeSeparateConsentAndHonorsTheCommittedFloor(bool includeData, bool rollback)
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var handler = setup.OfferUpdate();
        using var feed = handler.Open();
        var before = setup.SelectionWithoutFeed();
        var report = await setup.Install.StageFeedWithReportAsync(setup.Build, feed, includeData, setup.Ct);
        var release = report.Release;
        Assert.Equal("full", report.Kind);
        Assert.Equal(handler.ResponseBytes, report.DownloadedBytes);
        Assert.Equal(0, report.ReusedBytes);
        Assert.Equal(3, release.Sequence);
        Assert.Equal(includeData, release.IncludeData);
        var expected = handler.Offer.Files.Where(f => includeData || f.Component == "app").Select(f => f.Path);
        Assert.Equal(expected.Order(StringComparer.Ordinal), handler.Requested.Order(StringComparer.Ordinal));
        using (var staged = release.Verify(setup.Root, setup.Publisher, 1))
            Assert.Equal(includeData, File.Exists(Path.Combine(staged.Root, PilotInventory.DataFile)));
        handler.Requested.Clear();
        var again = await setup.Install.StageFeedAsync(setup.Build, feed, includeData, setup.Ct);
        Assert.Equal(release.Digest, again.Digest);
        Assert.Empty(handler.Requested);
        Assert.Equal(before, setup.SelectionWithoutFeed());
        Assert.Equal(3, setup.Install.Read().Feed?.Sequence);

        var consent = setup.Install.Consent(release, DateTimeOffset.UtcNow.AddMinutes(2));
        var state = await setup.Install.ActivateFeedAsync(setup.Build, feed, release, consent, setup.Ct,
            startupMode: rollback ? "fail" : "normal");
        Assert.True(state.Phase == (rollback ? PilotPhase.RolledBack : PilotPhase.Stable), state.Result);
        Assert.Equal(rollback ? setup.Baseline.Digest : release.Digest, state.Selected.Digest);
        Assert.Equal(3, state.SequenceFloor);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            setup.Install.StageFeedAsync(setup.Build, feed, includeData, setup.Ct));
        Assert.Empty(handler.Requested);
    }

    [Theory]
    [InlineData("signature")]
    [InlineData("stale")]
    [InlineData("held")]
    [InlineData("expired")]
    [InlineData("installation")]
    public async Task ManagedTransactionFeedAuthenticatesBeforeFetchingAnyObject(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var handler = setup.OfferUpdate();
        using var feed = handler.Open();
        var offer = handler.Offer;
        switch (fault)
        {
            case "signature": handler.BadSignature = true; break;
            case "stale": handler.Offer = offer with { Sequence = 1 }; break;
            case "held": handler.Offer = offer with { Held = true }; break;
            case "expired": handler.Offer = offer with { Expires = 1 }; break;
            case "installation": handler.Offer = offer with { InstallId = new string('0', 64) }; break;
        }
        var before = setup.SelectionBytes();
        var generations = setup.GenerationNames();
        await Assert.ThrowsAsync<InvalidDataException>(() => setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct));
        Assert.Empty(handler.Requested);
        if (fault == "held") Assert.True(setup.Install.Read().Feed?.Held);
        else Assert.Equal(before, setup.SelectionBytes());
        Assert.Equal(generations, setup.GenerationNames());
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("short")]
    [InlineData("cancel")]
    [InlineData("changed")]
    [InlineData("bad-recheck")]
    public async Task ManagedTransactionFeedFailedDownloadPreservesSelectionAndCanRetry(string fault)
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var handler = setup.OfferUpdate();
        using var feed = handler.Open();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(setup.Ct);
        var initial = handler.Offer;
        handler.OnSecondObject = bytes =>
        {
            switch (fault)
            {
                case "corrupt": bytes[0] ^= 1; break;
                case "short": bytes = bytes[..^1]; break;
                case "cancel": cancel.Cancel(); break;
                case "changed": handler.Offer = initial with { Sequence = 4 }; break;
                case "bad-recheck": handler.BadSignature = true; break;
            }
            return Task.FromResult(bytes);
        };
        var before = setup.SelectionWithoutFeed();
        var generations = setup.GenerationNames();
        Task Stage() => setup.Install.StageFeedAsync(setup.Build, feed, true, cancel.Token);
        if (fault == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Stage);
        else await Assert.ThrowsAsync<InvalidDataException>(Stage);
        Assert.True(handler.Requested.Count >= 2);
        Assert.Equal(before, setup.SelectionWithoutFeed());
        Assert.Equal(generations, setup.GenerationNames());

        handler.OnSecondObject = null;
        handler.BadSignature = false;
        // A signed superseding offer cannot be forgotten when downloads fail.
        if (fault == "changed") Assert.Equal(4, setup.Install.Read().Feed?.Sequence);
        else handler.Offer = initial;
        var release = await setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct);
        Assert.Contains(release.Digest, setup.GenerationNames());
        Assert.Equal(before, setup.SelectionWithoutFeed());
    }

    [Fact]
    public async Task ManagedTransactionFeedRechecksBytesEvenOnACacheHit()
    {
        using var setup = new ManagedSetup();
        await setup.EnrollAsync();
        var handler = setup.OfferUpdate();
        using var feed = handler.Open();
        var release = await setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct);
        var data = Path.Combine(setup.Root, "generations", release.Digest, PilotInventory.DataFile);
        var bytes = File.ReadAllBytes(data);
        bytes[0] ^= 1;
        File.WriteAllBytes(data, bytes);
        handler.Requested.Clear();
        await Assert.ThrowsAsync<InvalidDataException>(() => setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct));
        Assert.Empty(handler.Requested);
        Assert.Equal(bytes, File.ReadAllBytes(data));
        Assert.Equal(setup.Baseline.Digest, setup.Install.Read().Selected.Digest);
    }

    [Fact]
    public async Task ManagedTransactionFeedAllowsHandoffDuringFetchAndRefusesStalePublication()
    {
        using var setup = new ManagedSetup();
        await setup.StartAsync();
        var handler = setup.OfferUpdate();
        using var feed = handler.Open();
        var nextHandler = setup.OfferUpdate();
        nextHandler.Offer = nextHandler.Offer with { Sequence = 4 };
        using var nextFeed = nextHandler.Open();
        string[]? generations = null;
        handler.OnSecondObject = async bytes =>
        {
            var next = await setup.Install.StageFeedAsync(setup.Build, nextFeed, true, setup.Ct);
            var consent = setup.Install.Consent(next, DateTimeOffset.UtcNow.AddMinutes(1));
            var state = await setup.Install.ActivateFeedAsync(setup.Build, nextFeed, next, consent, setup.Ct);
            Assert.True(state.Phase == PilotPhase.Stable, state.Result);
            generations = setup.GenerationNames().Where(n => !n.StartsWith(".preparing-", StringComparison.Ordinal)).ToArray();
            return bytes;
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            setup.Install.StageFeedAsync(setup.Build, feed, true, setup.Ct));
        Assert.Equal(4, setup.Install.Read().Selected.Sequence);
        Assert.Equal(generations, setup.GenerationNames());
    }
}
