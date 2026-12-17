using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Security.Cryptography;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal enum InspectMode { Auto, Utf8, Utf16Le, Utf16Be, Latin1, Hex }
internal readonly record struct FileHit(long Offset, int Length);
internal readonly record struct HighlightSpan(int Start, int Length);
internal sealed record FilePage(InspectMode Mode, long Start, long End, long Length, string Version, string Display,
    HighlightSpan[] Highlights, FileHit? Match)
{
    internal int Capacity => FileInspector.Capacity(Mode);
    public long Previous => Math.Max(0, Start - Capacity);
    public bool Last => End >= Length;
}

/// <summary>A bounded read-only viewer. All offsets are absolute byte positions, including any BOM.</summary>
internal static partial class FileInspector
{
    internal static int Capacity(InspectMode mode) => mode == InspectMode.Hex ? 512 : 8192;

    internal static string Name(InspectMode mode) => mode switch
    {
        InspectMode.Utf8 => "UTF-8",
        InspectMode.Utf16Le => "UTF-16 LE",
        InspectMode.Utf16Be => "UTF-16 BE",
        InspectMode.Latin1 => "Latin-1",
        InspectMode.Hex => "Hex",
        _ => "Automatic",
    };

    internal static long ParseOffset(string text, long length)
    {
        var input = text.Trim();
        if (input.EndsWith('%') && decimal.TryParse(input.AsSpan(0, input.Length - 1), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var percent) && percent is >= 0 and <= 100)
            return (long)(length * percent / 100);
        var hex = input.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (long.TryParse(input.AsSpan(hex ? 2 : 0), hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
            CultureInfo.InvariantCulture, out var offset) && offset >= 0 && offset <= length)
            return offset;
        throw new InvalidDataException($"Use a byte offset from 0 to {length}, a hex value such as 0x100, or a percentage.");
    }

    private static Encoding Codec(InspectMode mode) => mode switch
    {
        InspectMode.Utf16Le => Encoding.Unicode,
        InspectMode.Utf16Be => Encoding.BigEndianUnicode,
        InspectMode.Latin1 => Encoding.Latin1,
        _ => Encoding.UTF8,
    };

    private static InspectMode Detect(FileStream input)
    {
        Span<byte> buffer = stackalloc byte[4096];
        var bytes = buffer[..(int)Math.Min(input.Length, buffer.Length)];
        input.ReadExactly(bytes);
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) return InspectMode.Utf8;
        if (bytes.StartsWith(Encoding.Unicode.Preamble)) return InspectMode.Utf16Le;
        if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) return InspectMode.Utf16Be;
        var controls = 0;
        foreach (var b in bytes)
        {
            if (b == 0) return InspectMode.Hex;
            if (b is < 9 or 11 or > 13 and < 32) controls++;
        }
        if (controls > bytes.Length / 50) return InspectMode.Hex;
        while (bytes.Length > 0)
        {
            var status = Rune.DecodeFromUtf8(bytes, out _, out var read);
            if (status == OperationStatus.NeedMoreData && input.Length > buffer.Length) break;
            if (status != OperationStatus.Done) return InspectMode.Hex;
            bytes = bytes[read..];
        }
        return InspectMode.Utf8;
    }

    // Hash the same open file before trusting a search offset. Larger logs
    // need only one scratch block and a cancellation check between reads.
    internal static bool MatchesSearch(Stream input, ContentHit hit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        const long largestSearch = 256L * 1024 * 1024;
        var length = input.Length;
        if (length > largestSearch || hit.Sha256 is not { Length: 64 } || hit.ByteOffset > length
            || hit.ByteLength > length - hit.ByteOffset) return false;
        Span<byte> expected = stackalloc byte[SHA256.HashSizeInBytes];
        if (Convert.FromHexString(hit.Sha256, expected, out _, out _) != OperationStatus.Done) return false;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(length, 128 * 1024));
        try
        {
            input.Position = 0;
            var remaining = length;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                var count = input.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (count == 0) return false;
                hash.AppendData(buffer, 0, count);
                remaining -= count;
            }
            token.ThrowIfCancellationRequested();
            Span<byte> actual = stackalloc byte[SHA256.HashSizeInBytes];
            hash.GetHashAndReset(actual);
            return input.Length == length && expected.SequenceEqual(actual);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            input.Position = 0;
        }
    }

    internal static Task<FilePage> ReadAsync(string path, InspectMode mode, long offset, CancellationToken token,
        string? expected = null, bool tail = false, FileHit? match = null, ContentHit? origin = null) =>
        PathProbe.Shared.RunAsync(path, deadline =>
        {
            using var input = FileRevision.OpenForViewing(path);
            var version = FileRevision.ViewerVersion(input);
            if (expected is not null && expected != version) throw Changed();
            if (origin is not null && MatchesSearch(input, origin, deadline))
            {
                offset = origin.ByteOffset;
                match = new(offset, (int)origin.ByteLength);
            }
            if (mode == InspectMode.Auto)
            {
                mode = Detect(input);
                // The search service fully decoded the matched file. Some
                // UTF-8 logs have enough control codes to look binary in a sample.
                if (origin is not null && match is not null && mode == InspectMode.Hex) mode = InspectMode.Utf8;
            }
            var length = input.Length;
            var maximum = Capacity(mode);
            if (offset < 0 || match is { } hit && (hit.Offset != offset || hit.Length < 0 || hit.Length > length - offset))
                throw new InvalidDataException("That offset is outside the file.");
            if (match is not null && mode != InspectMode.Hex) offset = Math.Max(0, offset - 72);
            var last = tail || offset >= length;
            if (last) offset = Math.Max(0, length - maximum);
            if (mode == InspectMode.Hex) offset = offset / 16 * 16;
            var end = last ? length : offset + Math.Min(length - offset, maximum);
            var begin = Math.Max(0, offset - 4);
            var buffer = new byte[checked((int)(end - begin + Math.Min(length - end, 4)))];
            input.Position = begin;
            input.ReadExactly(buffer);
            if (!tail && (FileRevision.ViewerVersion(input) != version || FileRevision.Read(path) != version)) throw Changed();

            var from = Boundary(buffer, (int)(offset - begin), begin, mode);
            var to = end == length ? buffer.Length : Boundary(buffer, (int)(end - begin), begin, mode);
            var page = buffer.AsSpan(from, to - from);
            var start = begin + from;
            List<HighlightSpan> highlights = [];
            string display;
            if (mode == InspectMode.Hex)
                display = HexRows(page, start, match, highlights);
            else
            {
                var codec = Codec(mode);
                var skip = start == 0 && page.StartsWith(codec.Preamble) ? codec.Preamble.Length : 0;
                display = Text(page[skip..], codec);
                if (match is { } mark)
                {
                    var index = (int)(mark.Offset - start);
                    if (index >= skip && index < page.Length)
                    {
                        int before = Text(page[skip..index], codec).Length;
                        var visible = Math.Min(mark.Length, page.Length - index);
                        int chars = Text(page.Slice(index, visible), codec).Length;
                        if (chars > 0 && before + chars <= display.Length) highlights.Add(new(before, chars));
                    }
                }
            }
            return Task.FromResult(new FilePage(mode, start, begin + to, length, version, display, [.. highlights], match));
        }, TimeSpan.FromSeconds(origin is null ? 10 : 60), token);

    private static string Text(ReadOnlySpan<byte> bytes, Encoding codec) =>
        codec.GetString(bytes).ReplaceLineEndings("\n").Replace('\0', '\u2400');

    internal static IOException Changed() =>
        new("The file changed. Reload it before continuing, or follow the end of a growing log.");

    // The four extra bytes on either side preserve a complete Unicode scalar
    // and a CRLF pair across page boundaries. Invalid sequences stay visible.
    private static int Boundary(ReadOnlySpan<byte> data, int index, long origin, InspectMode mode)
    {
        if (mode == InspectMode.Hex || index >= data.Length) return index;
        if (mode is InspectMode.Utf16Le or InspectMode.Utf16Be)
        {
            index -= (int)((index + origin) % 2);
            if (index >= 2 && index + 2 <= data.Length)
            {
                char previous = Unit(data[(index - 2)..], mode), current = Unit(data[index..], mode);
                if (char.IsHighSurrogate(previous) && char.IsLowSurrogate(current) || previous == '\r' && current == '\n')
                    index -= 2;
            }
            return index;
        }
        if (mode == InspectMode.Utf8 && (data[index] & 0xc0) == 0x80)
        {
            for (int back = 1; back <= Math.Min(3, index); back++)
                if (Rune.DecodeFromUtf8(data[(index - back)..], out _, out var read) == OperationStatus.Done && read > back)
                    return index - back;
        }
        return index > 0 && data[index] == 10 && data[index - 1] == 13 ? index - 1 : index;
    }

    private static char Unit(ReadOnlySpan<byte> data, InspectMode mode) =>
        (char)(mode == InspectMode.Utf16Be ? BinaryPrimitives.ReadUInt16BigEndian(data) : BinaryPrimitives.ReadUInt16LittleEndian(data));

    private static string HexRows(ReadOnlySpan<byte> bytes, long start, FileHit? hit, List<HighlightSpan> spans)
    {
        var rows = new StringBuilder();
        for (int row = 0; row < bytes.Length; row += 16)
        {
            if (row > 0) rows.Append('\n');
            rows.Append((start + row).ToString("X12", CultureInfo.InvariantCulture)).Append("   ");
            for (int n = 0; n < 16; n++)
            {
                if (n == 8) rows.Append(' ');
                if (row + n >= bytes.Length) rows.Append("   ");
                else
                {
                    if (Matches(start + row + n, hit)) spans.Add(new(rows.Length, 2));
                    rows.Append(bytes[row + n].ToString("X2", CultureInfo.InvariantCulture)).Append(' ');
                }
            }
            rows.Append("  ");
            for (int n = 0; n < 16 && row + n < bytes.Length; n++)
            {
                if (Matches(start + row + n, hit)) spans.Add(new(rows.Length, 1));
                var b = bytes[row + n];
                rows.Append(b is >= 32 and <= 126 ? (char)b : '·');
            }
        }
        return rows.ToString();

        static bool Matches(long offset, FileHit? hit) =>
            hit is { } value && offset >= value.Offset && offset - value.Offset < value.Length;
    }
}
