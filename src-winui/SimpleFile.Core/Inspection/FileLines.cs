using System.Buffers;
using System.Diagnostics;
using System.Globalization;

namespace SimpleFile.Core;

internal static partial class FileInspector
{
    private static readonly SearchValues<byte> Utf8Breaks = SearchValues.Create(new byte[] { 10, 12, 13, 0xc2, 0xe2 });
    private static readonly SearchValues<byte> SingleByteBreaks = SearchValues.Create(new byte[] { 10, 12, 13, 0x85 });

    internal static long? ParseLine(string text)
    {
        var span = text.AsSpan().Trim();
        if (span.IsEmpty || span[0] is not ('L' or 'l' or '#')) return null;
        if (long.TryParse(span[1..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0)
            return value;
        throw new InvalidDataException("Use L followed by a line number starting at 1.");
    }

    // Return the first byte after a logical line ending. Two look-ahead
    // bytes let CRLF and UTF-8 separators span blocks without double counting.
    private static int BreakEnd(ReadOnlySpan<byte> data, int limit, InspectMode mode)
    {
        if (mode is InspectMode.Utf16Le or InspectMode.Utf16Be)
        {
            for (var i = 0; i < limit && i + 1 < data.Length; i += 2)
            {
                var value = Unit(data[i..], mode);
                if (value == '\r')
                    return i + 3 < data.Length && Unit(data[(i + 2)..], mode) == '\n' ? i + 4 : i + 2;
                if (value is '\n' or '\f' or '\u0085' or '\u2028' or '\u2029') return i + 2;
            }
            return -1;
        }
        var utf8 = mode == InspectMode.Utf8;
        var starts = utf8 ? Utf8Breaks : SingleByteBreaks;
        for (var i = 0; i < limit; i++)
        {
            var next = data[i..limit].IndexOfAny(starts);
            if (next < 0) return -1;
            i += next;
            var rest = data[i..];
            if (rest[0] == '\r') return i + (rest is [_, 10, ..] ? 2 : 1);
            if (rest[0] is 10 or 12 || !utf8) return i + 1;
            if (rest is [0xc2, 0x85, ..]) return i + 2;
            if (rest is [0xe2, 0x80, 0xa8 or 0xa9, ..]) return i + 3;
        }
        return -1;
    }

    internal static Task<long> LineOffsetAsync(string path, FilePage page, long line,
        IProgress<double>? progress, CancellationToken token)
    {
        if (line < 1) throw new InvalidDataException("The first line is 1.");
        if (page.Mode == InspectMode.Hex) throw new InvalidDataException("Choose a text format to go to a line.");
        return PathProbe.Shared.RunAsync(path, ct =>
        {
            using var file = FileRevision.OpenForViewing(path);
            if (file.Length != page.Length || FileRevision.ViewerVersion(file) != page.Version) throw Changed();
            var report = Stopwatch.StartNew();
            long number = 1, position = 0;
            var buffer = ArrayPool<byte>.Shared.Rent(SearchChunk + 2);
            try
            {
                while (position < page.Length && number < line)
                {
                    ct.ThrowIfCancellationRequested();
                    var bytes = buffer.AsSpan(0, (int)Math.Min(SearchChunk + 2, page.Length - position));
                    file.Position = position;
                    file.ReadExactly(bytes);
                    int index = 0, limit = Math.Min(SearchChunk, bytes.Length);
                    while (index < limit && number < line)
                    {
                        var end = BreakEnd(bytes[index..], limit - index, page.Mode);
                        if (end < 0) { index = limit; break; }
                        index += end;
                        number++;
                    }
                    position += index;
                    if (report.ElapsedMilliseconds >= 80)
                    {
                        progress?.Report((double)position / page.Length);
                        report.Restart();
                    }
                }
                ct.ThrowIfCancellationRequested();
                if (FileRevision.ViewerVersion(file) != page.Version || FileRevision.Read(path) != page.Version) throw Changed();
                if (number != line) throw new InvalidDataException($"The last line is {number:N0}.");
                return Task.FromResult(position);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }, Timeout.InfiniteTimeSpan, token);
    }
}
