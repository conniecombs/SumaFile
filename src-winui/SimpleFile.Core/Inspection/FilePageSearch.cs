using System.Buffers;
using System.Diagnostics;
using System.Text;

namespace SimpleFile.Core;

internal static partial class FileInspector
{
    internal const int SearchChunk = 256 * 1024;
    private static byte[] Pattern(InspectMode mode, string query)
    {
        if (string.IsNullOrEmpty(query) || query.Length > 1024)
            throw new InvalidDataException("Enter a search value of up to 1,024 characters.");
        if (mode == InspectMode.Hex)
        {
            var hex = string.Concat(query.Where(c => !char.IsWhiteSpace(c)));
            if (hex.Length is 0 or > 512 || hex.Length % 2 != 0 || !hex.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Enter up to 256 pairs of hexadecimal digits, such as 50 4B 03 04.");
            return Convert.FromHexString(hex);
        }
        var codec = (Encoding)Codec(mode).Clone();
        codec.EncoderFallback = EncoderFallback.ExceptionFallback;
        try { return codec.GetBytes(query); }
        catch (EncoderFallbackException)
        {
            throw new InvalidDataException($"The search value cannot be expressed in {Name(mode)}.");
        }
    }

    /// <summary>
    /// Each block owns a range of candidate starting bytes. The trailing
    /// overlap finds matches across reads in either direction, including
    /// occurrences that overlap a previous match.
    /// </summary>
    internal static Task<(FileHit? Hit, bool Wrapped)> FindAsync(string path, FilePage page, string query, bool previous,
        bool repeat, IProgress<double>? progress, CancellationToken token)
    {
        var pattern = Pattern(page.Mode, query);
        return PathProbe.Shared.RunAsync<(FileHit?, bool)>(path, ct =>
        {
            using var input = FileRevision.OpenForViewing(path);
            if (input.Length != page.Length || FileRevision.ViewerVersion(input) != page.Version) throw Changed();
            var upper = Math.Max(0L, page.Length - pattern.Length + 1);
            var split = Math.Clamp(repeat && page.Match is { } last
                ? previous ? last.Offset : last.Offset + 1
                : previous ? page.End : page.Start, 0L, upper);
            var align = page.Mode is InspectMode.Utf16Be or InspectMode.Utf16Le;
            var report = Stopwatch.StartNew();
            long visited = 0;
            var buffer = ArrayPool<byte>.Shared.Rent(SearchChunk + pattern.Length - 1);
            try
            {
                FileHit? Scan(long low, long high)
                {
                    while (low < high)
                    {
                        ct.ThrowIfCancellationRequested();
                        int count = (int)Math.Min(SearchChunk, high - low);
                        long offset = previous ? high - count : low;
                        input.Position = offset;
                        var bytes = buffer.AsSpan(0, count + pattern.Length - 1);
                        input.ReadExactly(bytes);
                        var start = 0;
                        while (bytes.Length >= pattern.Length)
                        {
                            int found = previous ? bytes.LastIndexOf(pattern) : bytes.IndexOf(pattern);
                            if (found < 0) break;
                            var at = offset + start + found;
                            if (!align || (at & 1) == 0) return new FileHit(at, pattern.Length);
                            // A UTF-16 byte pattern can straddle two code units.
                            if (previous) bytes = bytes[..(found + pattern.Length - 1)];
                            else
                            {
                                start += found + 1;
                                bytes = bytes[(found + 1)..];
                            }
                        }
                        if (previous) high -= count;
                        else low += count;
                        visited += count;
                        if (report.ElapsedMilliseconds >= 80)
                        {
                            progress?.Report((double)visited / upper);
                            report.Restart();
                        }
                    }
                    return null;
                }
                var hit = previous ? Scan(0, split) : Scan(split, upper);
                var wrapped = hit is null && (previous ? split < upper : split > 0);
                if (wrapped) hit = previous ? Scan(split, upper) : Scan(0, split);
                ct.ThrowIfCancellationRequested();
                if (FileRevision.ViewerVersion(input) != page.Version || FileRevision.Read(path) != page.Version)
                    throw Changed();
                return Task.FromResult((hit, wrapped));
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }, Timeout.InfiniteTimeSpan, token);
    }
}
