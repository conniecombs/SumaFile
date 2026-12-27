using System.Net;
using System.Security.Cryptography;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class LocalCopyFeedTransportTests
{
    private static readonly Uri Origin = new("https://updates.invalid:8443/");

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("Cookie"));
            return Task.FromResult(reply(request));
        }
    }

    // StreamContent cannot infer a length. Count actual reads, including the extra byte probe.
    private sealed class Chunks(byte[] bytes, Action? afterRead = null) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        internal int BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var count = await base.ReadAsync(buffer[..Math.Min(buffer.Length, 8192)], ct);
            BytesRead += count;
            afterRead?.Invoke();
            return count;
        }
    }

    private static HttpResponseMessage Chunked(Stream input)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(input) };
        response.Headers.TransferEncodingChunked = true;
        return response;
    }

    private static PilotInventoryEntry Entry(byte[] payload) =>
        new("app", PilotInventory.Executable, payload.Length, Convert.ToHexStringLower(SHA256.HashData(payload)));

    [Theory]
    [InlineData("relative")]
    [InlineData("http://updates.invalid/")]
    [InlineData("https://name:secret@updates.invalid/")]
    [InlineData("https://updates.invalid/subdir/..")]
    [InlineData("https://updates.invalid/path")]
    [InlineData("https://updates.invalid/?q=1")]
    [InlineData("https://updates.invalid/#fragment")]
    public void OnlyBareHttpsOriginsAreAllowed(string value)
    {
        var origin = new Uri(value, UriKind.RelativeOrAbsolute);
        Assert.Throws<ArgumentException>(() => new PilotFeedTransport(origin, new Handler(_ => throw new InvalidOperationException())));
    }

    [Fact]
    public async Task ReadsExactRawMetadataAndStreamsPayloadByDigestOnly()
    {
        byte[] manifest = new byte[PilotInventory.MaxManifestBytes];
        manifest[0] = 255;
        byte[] signature = new byte[64];
        byte[] payload = new byte[140_001];
        payload[^1] = 99;
        var entry = Entry(payload);
        using var feed = new PilotFeedTransport(Origin, new Handler(request =>
        {
            Assert.Equal(Origin.Authority, request.RequestUri!.Authority);
            Assert.Equal(Origin.Scheme, request.RequestUri.Scheme);
            var bytes = request.RequestUri.PathAndQuery switch
            {
                "/v1/manifest.json" => manifest,
                "/v1/manifest.sig" => signature,
                var path when path == "/v1/objects/" + entry.Sha256 => payload,
                _ => throw new InvalidOperationException("Unexpected request."),
            };
            return Chunked(new Chunks(bytes));
        }));
        Assert.Equal(manifest, await feed.ReadManifestAsync(default));
        Assert.Equal(signature, await feed.ReadSignatureAsync(default));
        using var output = new MemoryStream();
        await feed.CopyPayloadAsync(entry, output, default);
        Assert.Equal(payload, output.ToArray());
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("partial")]
    [InlineData("range")]
    [InlineData("gzip")]
    [InlineData("transfer")]
    [InlineData("short")]
    [InlineData("long")]
    [InlineData("empty")]
    public async Task MetadataRejectsUnexpectedHeadersAndFalseLengths(string fault)
    {
        using var feed = new PilotFeedTransport(Origin, new Handler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(fault == "empty" ? [] : [1, 2]),
            };
            switch (fault)
            {
                case "redirect": response.StatusCode = HttpStatusCode.Found; break;
                case "partial": response.StatusCode = HttpStatusCode.PartialContent; break;
                case "range": response.Content.Headers.ContentRange = new(0, 1, 3); break;
                case "gzip": response.Content.Headers.ContentEncoding.Add("gzip"); break;
                case "transfer": response.Headers.TransferEncoding.ParseAdd("gzip, chunked"); break;
                case "short": response.Content.Headers.ContentLength = 3; break;
                case "long": response.Content.Headers.ContentLength = 1; break;
            }
            return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => feed.ReadManifestAsync(default));
    }

    [Fact]
    public async Task BundleIndexRequiresAnExactTargetAndBoundedRawMetadata()
    {
        var stream = new Chunks(new byte[PilotInventory.MaxBundleIndex * 2]);
        var digest = Entry([1]).Sha256;
        using var feed = new PilotFeedTransport(Origin, new Handler(request =>
        {
            Assert.Equal("/v1/bundles/" + digest + ".json", request.RequestUri!.PathAndQuery);
            return Chunked(stream);
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => feed.ReadBundleIndexAsync("../" + digest, default));
        Assert.Equal(0, stream.BytesRead);
        await Assert.ThrowsAsync<InvalidDataException>(() => feed.ReadBundleIndexAsync(digest, default));
        Assert.Equal(PilotInventory.MaxBundleIndex + 1, stream.BytesRead);
    }

    [Theory]
    [InlineData("absent", 0)]
    [InlineData("gone", 0)]
    [InlineData("declared", 0)]
    [InlineData("truncated", 2)]
    [InlineData("corrupt", 3)]
    [InlineData("oversize", 4)]
    [InlineData("redirect", -1)]
    [InlineData("origin", -1)]
    [InlineData("encoding", -1)]
    [InlineData("unauthorized", -1)]
    public async Task BundleFallbackAppliesOnlyToMissingOrDamagedBodies(string fault, int expected)
    {
        var plan = new PilotBundle("full", null, 3, Entry([1, 2, 3]).Sha256, []);
        using var output = new MemoryStream();
        using var feed = new PilotFeedTransport(Origin, new Handler(request =>
        {
            Assert.Equal("/v1/objects/" + plan.Sha256, request.RequestUri!.PathAndQuery);
            var response = Chunked(new Chunks(new byte[fault switch { "truncated" => 2, "oversize" => 6, _ => 3 }]));
            switch (fault)
            {
                case "absent": response.StatusCode = HttpStatusCode.NotFound; break;
                case "gone": response.StatusCode = HttpStatusCode.Gone; break;
                case "declared":
                    response.Headers.TransferEncoding.Clear();
                    response.Content.Headers.ContentLength = 8;
                    break;
                case "redirect": response.StatusCode = HttpStatusCode.Found; break;
                case "origin": response.RequestMessage = new(HttpMethod.Get, "https://elsewhere.invalid/"); break;
                case "encoding": response.Content.Headers.ContentEncoding.Add("gzip"); break;
                case "unauthorized": response.StatusCode = HttpStatusCode.Unauthorized; break;
            }
            return response;
        }));
        if (expected < 0)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => feed.TryCopyBundleAsync(plan, output, default));
            Assert.Equal(0, output.Length);
            return;
        }
        var result = await feed.TryCopyBundleAsync(plan, output, default);
        Assert.False(result.Verified);
        Assert.Equal(expected, result.Received);
        Assert.True(output.Length <= plan.Length);
    }

    [Fact]
    public async Task ChunkedManifestStopsAtTheFirstByteOverBudget()
    {
        var stream = new Chunks(new byte[2 * PilotInventory.MaxManifestBytes]);
        using var feed = new PilotFeedTransport(Origin, new Handler(_ => Chunked(stream)));
        await Assert.ThrowsAsync<InvalidDataException>(() => feed.ReadManifestAsync(default));
        Assert.Equal(PilotInventory.MaxManifestBytes + 1, stream.BytesRead);
    }

    [Theory]
    [InlineData(63)]
    [InlineData(65)]
    public async Task SignatureRequiresExactLength(int length)
    {
        using var feed = new PilotFeedTransport(Origin, new Handler(_ => Chunked(new Chunks(new byte[length]))));
        await Assert.ThrowsAsync<InvalidDataException>(() => feed.ReadSignatureAsync(default));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task TruncatedCorruptOrOversizedPayloadFails(int length)
    {
        var entry = Entry([1, 2, 3]);
        using var feed = new PilotFeedTransport(Origin, new Handler(_ => Chunked(new Chunks(new byte[length]))));
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => feed.CopyPayloadAsync(entry, output, default));
        Assert.True(output.Length <= entry.Length);
    }

    [Fact]
    public async Task RejectsInvalidObjectIdentifiersAndLengthsBeforeSending()
    {
        using var feed = new PilotFeedTransport(Origin, new Handler(_ => throw new InvalidOperationException()));
        var entry = Entry([1]);
        foreach (var invalid in new[] { entry with { Length = 0 }, entry with { Length = PilotInventory.MaxFile + 1 },
            entry with { Sha256 = "../" + new string('a', 61) } })
            await Assert.ThrowsAsync<InvalidDataException>(() => feed.CopyPayloadAsync(invalid, Stream.Null, default));
    }

    [Fact]
    public async Task CancellationDuringBodyReadStopsBeforeTheNextWrite()
    {
        var bytes = new byte[32 * 1024];
        using var cancel = new CancellationTokenSource();
        var stream = new Chunks(bytes, cancel.Cancel);
        using var feed = new PilotFeedTransport(Origin, new Handler(_ => Chunked(stream)));
        using var output = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => feed.CopyPayloadAsync(Entry(bytes), output, cancel.Token));
        Assert.Equal(0, output.Length);
        Assert.Equal(8192, stream.BytesRead);
    }
}
