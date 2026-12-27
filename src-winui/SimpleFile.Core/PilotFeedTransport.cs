using System.Net;
using System.Security.Cryptography;

namespace SimpleFile.Core;

// The caller supplies the trusted origin and one deadline for the full operation.
// Feed bytes never choose a host, file name, credentials or redirect target.
internal sealed class PilotFeedTransport : IDisposable
{
    private const int SignatureBytes = 64;
    private readonly HttpClient _client;

    internal PilotFeedTransport(Uri origin, HttpMessageHandler? handler = null)
    {
        // Check the original path too. Uri can normalize /folder/.. to just /.
        var authority = origin.OriginalString.AsSpan();
        if (authority.EndsWith("/")) authority = authority[..^1];
        if (!origin.IsAbsoluteUri || origin.Scheme != Uri.UriSchemeHttps || origin.Host.Length == 0 ||
            !origin.IsWellFormedOriginalString() || origin.PathAndQuery != "/" || origin.Fragment.Length != 0 ||
            authority["https://".Length..].ContainsAny('/', '@'))
            throw new ArgumentException("Expected a bare HTTPS feed origin.", nameof(origin));

        _client = new HttpClient(handler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            UseProxy = false,
            Credentials = null,
            ActivityHeadersPropagator = null,
            MaxResponseHeadersLength = 16, // KiB
            MaxResponseDrainSize = 0,
            ConnectTimeout = TimeSpan.FromSeconds(10),
        }) { BaseAddress = origin, Timeout = Timeout.InfiniteTimeSpan };
    }

    internal Task<byte[]> ReadManifestAsync(CancellationToken ct) =>
        ReadMetadataAsync("/v1/manifest.json", 1, PilotInventory.MaxManifestBytes, ct);

    internal Task<byte[]> ReadSignatureAsync(CancellationToken ct) =>
        ReadMetadataAsync("/v1/manifest.sig", SignatureBytes, SignatureBytes, ct);

    internal async Task<PilotBundleSet> ReadBundleIndexAsync(string digest, CancellationToken ct)
    {
        if (!PilotInventory.IsDigest(digest)) throw new InvalidDataException("Invalid bundle target.");
        var path = "/v1/bundles/" + digest;
        var index = await ReadMetadataAsync(path + ".json", 1, PilotInventory.MaxBundleIndex, ct);
        var signature = await ReadMetadataAsync(path + ".sig", SignatureBytes, SignatureBytes, ct);
        return new(index, signature);
    }

    private async Task<byte[]> ReadMetadataAsync(string path, int min, int max, CancellationToken ct)
    {
        using var destination = new MemoryStream(max);
        var result = await CopyAsync(path, destination, min, max, null, ct);
        if (!result.Complete) throw new InvalidDataException("Missing or damaged feed metadata.");
        return destination.ToArray();
    }

    // Only write into private staging. A failed check may leave untrusted bytes there.
    internal async Task CopyPayloadAsync(PilotInventoryEntry entry, Stream output, CancellationToken ct)
    {
        var result = await CopyObjectAsync(entry.Length, entry.Sha256, PilotInventory.MaxFile, output, ct);
        if (!result.Verified) throw new InvalidDataException("Missing or damaged feed object.");
    }

    // A payload may be absent or damaged. Never turn an unexpected origin,
    // status, framing or encoding into permission to fetch another object.
    internal Task<(bool Verified, long Received)> TryCopyBundleAsync(PilotBundle plan, MemoryStream output,
        CancellationToken ct) =>
        CopyObjectAsync(plan.Length, plan.Sha256, PilotInventory.MaxBundleBody, output, ct);

    private async Task<(bool Verified, long Received)> CopyObjectAsync(long length, string digest, long maximum,
        Stream output, CancellationToken ct)
    {
        if (length <= 0 || length > maximum || !PilotInventory.IsDigest(digest))
            throw new InvalidDataException("Invalid feed object.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var result = await CopyAsync("/v1/objects/" + digest, output, length, length, hash, ct);
        return (result.Complete && Convert.ToHexStringLower(hash.GetHashAndReset()) == digest, result.Received);
    }

    private async Task<(bool Complete, long Received)> CopyAsync(string path, Stream output, long min, long max,
        IncrementalHash? hash, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var address = new Uri(_client.BaseAddress!, path);
        using var response = await _client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct);
        var headers = response.Content.Headers;
        var length = headers.ContentLength;
        bool chunkedOnly = response.Headers.TransferEncoding.Count == 1 &&
            response.Headers.TransferEncodingChunked == true && length is null;
        if (response.RequestMessage?.RequestUri is { } actual && actual != address)
            throw new InvalidDataException("Unexpected feed origin.");
        if (headers.Contains("Content-Encoding") || headers.Contains("Content-Range") ||
            response.Headers.Contains("Transfer-Encoding") && !chunkedOnly)
            throw new InvalidDataException("Unexpected feed response.");
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return (false, 0);
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException("Unexpected feed status.");
        if (length < min || length > max) return (false, 0);

        using var input = await response.Content.ReadAsStreamAsync(ct);
        var bound = length ?? max;
        var buffer = new byte[Math.Min(bound, 64 * 1024)];
        long total = 0;
        while (true)
        {
            // Probe at most one byte past the bound, including for lengthless responses.
            int limit = (int)Math.Min(buffer.Length, bound - total + 1);
            int count;
            try { count = await input.ReadAsync(buffer.AsMemory(0, limit), ct); }
            catch (HttpIOException e) when (e.HttpRequestError == HttpRequestError.ResponseEnded)
            {
                ct.ThrowIfCancellationRequested();
                return (false, total);
            }
            ct.ThrowIfCancellationRequested();
            if (count == 0) break;
            total += count;
            if (total > bound) return (false, total);
            hash?.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        return (total >= min && (length is null || total == length), total);
    }

    public void Dispose() => _client.Dispose();
}
