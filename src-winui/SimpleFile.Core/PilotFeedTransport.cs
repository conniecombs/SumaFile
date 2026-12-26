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

    private async Task<byte[]> ReadMetadataAsync(string path, int min, int max, CancellationToken ct)
    {
        using var destination = new MemoryStream(max);
        await CopyAsync(path, destination, min, max, null, ct);
        return destination.ToArray();
    }

    // Only write into private staging. A failed check may leave untrusted bytes there.
    internal async Task CopyPayloadAsync(PilotInventoryEntry entry, Stream output, CancellationToken ct)
    {
        if (entry.Length is <= 0 or > PilotInventory.MaxFile || entry.Sha256 is not { Length: 64 } ||
            !entry.Sha256.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Invalid feed object.");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await CopyAsync("/v1/objects/" + entry.Sha256, output, entry.Length, entry.Length, hash, ct);
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != entry.Sha256)
            throw new InvalidDataException("Feed object digest mismatch.");
    }

    private async Task CopyAsync(string path, Stream output, long min, long max, IncrementalHash? hash, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var address = new Uri(_client.BaseAddress!, path);
        using var response = await _client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct);
        var headers = response.Content.Headers;
        var length = headers.ContentLength;
        bool chunkedOnly = response.Headers.TransferEncoding.Count == 1 &&
            response.Headers.TransferEncodingChunked == true && length is null;
        if (response.StatusCode != HttpStatusCode.OK ||
            response.RequestMessage?.RequestUri is { } actual && actual != address ||
            headers.Contains("Content-Encoding") || headers.Contains("Content-Range") ||
            response.Headers.Contains("Transfer-Encoding") && !chunkedOnly ||
            length < min || length > max)
            throw new InvalidDataException("Unexpected feed response.");

        using var input = await response.Content.ReadAsStreamAsync(ct);
        var bound = length ?? max;
        var buffer = new byte[Math.Min(bound, 64 * 1024)];
        long total = 0;
        while (true)
        {
            // Probe at most one byte past the bound, including for lengthless responses.
            int limit = (int)Math.Min(buffer.Length, bound - total + 1);
            int count = await input.ReadAsync(buffer.AsMemory(0, limit), ct);
            ct.ThrowIfCancellationRequested();
            if (count == 0) break;
            total += count;
            if (total > bound) throw new InvalidDataException("Oversized feed object.");
            hash?.AppendData(buffer, 0, count);
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        if (total < min || length.HasValue && total != length)
            throw new InvalidDataException("Truncated feed object.");
    }

    public void Dispose() => _client.Dispose();
}
