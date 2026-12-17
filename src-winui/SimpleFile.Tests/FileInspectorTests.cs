using System.Text;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FileInspectorTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();
    public void Dispose() => File.Delete(_path);
    private Task<FilePage> Read(long offset = 0, InspectMode mode = InspectMode.Auto) =>
        FileInspector.ReadAsync(_path, mode, offset, default);

    [Theory]
    [InlineData("0x100000001", 4294967297L)]
    [InlineData("2147483648", 2147483648L)]
    [InlineData("50%", 3000000000L)]
    [InlineData(" 12.5% ", 750000000L)]
    [InlineData("100%", 6000000000L)]
    public void AcceptsLargeDecimalHexAndPercentOffsets(string raw, long expected) =>
        Assert.Equal(expected, FileInspector.ParseOffset(raw, 6000000000));

    [Theory]
    [InlineData("-1")]
    [InlineData("10.5")]
    [InlineData("0xFFFFFFFFFFFFFFFF")]
    [InlineData("100.01%")]
    [InlineData("501")]
    public void RejectsOutOfBoundsOffsets(string raw) =>
        Assert.Throws<InvalidDataException>(() => FileInspector.ParseOffset(raw, 500));

    [Theory]
    [InlineData("L12", 12L)]
    [InlineData("l 3", 3L)]
    [InlineData("#12345678901", 12345678901)]
    [InlineData("10%", null)]
    [InlineData("0xF", null)]
    public void LineInputDoesNotOverrideByteModes(string text, long? expected) =>
        Assert.Equal(expected, FileInspector.ParseLine(text));

    [Theory]
    [InlineData("utf8", "\r\n")]
    [InlineData("utf8", "\u2028")]
    [InlineData("utf8", "\u0085")]
    [InlineData("utf16-le", "\r\n")]
    [InlineData("utf16-be", "\r\n")]
    [InlineData("latin", "\r\n")]
    public async Task LineSeeksHonorSplitEndingsEmptyLinesAndVeryLongLines(string format, string ending)
    {
        var codec = format switch
        {
            "utf16-le" => Encoding.Unicode, "utf16-be" => Encoding.BigEndianUnicode,
            "latin" => Encoding.Latin1, _ => Encoding.UTF8,
        };
        var width = codec.GetByteCount("x");
        var first = new string('x', (FileInspector.SearchChunk - codec.GetPreamble().Length) / width - 1);
        var pieces = new[] { first + ending, "A\n", "\r", "B\f", "C\r\n", "D\u0085", "" };
        await File.WriteAllTextAsync(_path, string.Concat(pieces), codec);
        var page = await Read(mode: format == "latin" ? InspectMode.Latin1 : InspectMode.Auto);
        long offset = 0;
        for (var i = 0; i < pieces.Length; i++)
        {
            Assert.Equal(offset, await FileInspector.LineOffsetAsync(_path, page, i + 1, null, default));
            offset += codec.GetByteCount(pieces[i]) + (i == 0 ? codec.GetPreamble().Length : 0);
        }
        Assert.Equal(page.Length, offset);
        await Assert.ThrowsAsync<InvalidDataException>(() => FileInspector.LineOffsetAsync(_path, page, 8, null, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileInspector.LineOffsetAsync(_path, page, 7, null,
            new CancellationToken(true)));
        await File.AppendAllTextAsync(_path, "new");
        await Assert.ThrowsAsync<IOException>(() => FileInspector.LineOffsetAsync(_path, page, 2, null, default));
    }

    [Fact]
    public void LineSeeksRejectInvalidInputAndBinaryMode()
    {
        Assert.Throws<InvalidDataException>(() => FileInspector.ParseLine("L0"));
        Assert.Throws<InvalidDataException>(() => FileInspector.ParseLine("L1.5"));
        var page = new FilePage(InspectMode.Hex, 0, 1, 1, "version", "00", [], null);
        Assert.Throws<InvalidDataException>(() => { _ = FileInspector.LineOffsetAsync(_path, page, 1, null, default); });
    }

    [Fact]
    public async Task EmptyAndSingleByteInputsRemainUsable()
    {
        var empty = await Read();
        Assert.True(empty.Last);
        Assert.Empty(empty.Display);
        Assert.Null((await FileInspector.FindAsync(_path, empty, "value", false, false, null, default)).Hit);
        await File.WriteAllBytesAsync(_path, [0]);
        var binary = await Read();
        Assert.Equal(InspectMode.Hex, binary.Mode);
        Assert.Contains("000000000000   00", binary.Display);
        Assert.Equal("␀", (await Read(mode: InspectMode.Utf8)).Display);
    }

    [Theory]
    [InlineData("utf8", 8191)]
    [InlineData("utf8-bom", 8187)]
    [InlineData("utf16-le", 4094)]
    [InlineData("utf16-be", 4094)]
    public async Task PageBreaksPreserveUnicodePairsAndLineBreaks(string encodingName, int padding)
    {
        var encoding = encodingName switch
        {
            "utf16-le" => Encoding.Unicode, "utf16-be" => Encoding.BigEndianUnicode,
            "utf8-bom" => Encoding.UTF8, _ => new UTF8Encoding(false),
        };
        foreach (var boundary in new[] { "🎨", "\r\n", "青" })
        {
            var text = new string('a', padding) + boundary + "again";
            await File.WriteAllTextAsync(_path, text, encoding);
            var first = await Read();
            var second = await Read(first.End, first.Mode);
            Assert.False(first.Last);
            Assert.True(second.Last);
            Assert.Equal(first.End, second.Start);
            Assert.Equal(text.ReplaceLineEndings("\n"), first.Display + second.Display);
            Assert.DoesNotContain('\uFFFD', (await Read(first.End + 1, first.Mode)).Display);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchAcrossBufferEdgesHighlightsMatchAndWraps(bool backwards)
    {
        const string name = "édition 🌿";
        var padding = new string('a', FileInspector.SearchChunk - 3);
        await File.WriteAllTextAsync(_path, padding + name + padding);
        var page = await Read(backwards ? long.MaxValue : 0);
        var found = await FileInspector.FindAsync(_path, page, name, backwards, false, null, default);
        Assert.Equal(FileInspector.SearchChunk - 3, found.Hit!.Value.Offset);
        Assert.False(found.Wrapped);
        var shown = await FileInspector.ReadAsync(_path, page.Mode, found.Hit.Value.Offset, default,
            page.Version, match: found.Hit);
        var highlight = Assert.Single(shown.Highlights);
        Assert.Equal(name, shown.Display.Substring(highlight.Start, highlight.Length));
        var wrapped = await FileInspector.FindAsync(_path, shown, name, backwards, true, null, default);
        Assert.True(wrapped.Wrapped);
        Assert.Equal(found.Hit, wrapped.Hit);
    }

    [Theory]
    [InlineData("utf8")]
    [InlineData("utf16-le")]
    [InlineData("utf16-be")]
    public async Task SearchResultUsesTheVerifiedRawBytesAndRefusesASameLengthEdit(string encodingName)
    {
        var codec = encodingName switch
        {
            "utf16-le" => Encoding.Unicode, "utf16-be" => Encoding.BigEndianUnicode, _ => Encoding.UTF8,
        };
        // The verified location is beyond the small-file search limit in every encoding.
        var before = string.Concat(Enumerable.Repeat("ordinary line\r\n", 150_000)) + "🌱 tea\r\n";
        const string query = "Résumé · 茶";
        await File.WriteAllTextAsync(_path, before + query + " done", codec);
        var stamp = File.GetLastWriteTimeUtc(_path);
        var hit = new ContentHit
        {
            Line = 150_002, Matched = query, ByteOffset = (uint)(codec.GetPreamble().Length + codec.GetByteCount(before)),
            ByteLength = (uint)codec.GetByteCount(query),
            Sha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(_path))),
        };
        Task<FilePage> Open() => FileInspector.ReadAsync(_path, InspectMode.Auto, 0, default, origin: hit);
        var page = await Open();
        var mark = Assert.Single(page.Highlights);
        Assert.Equal(query, page.Display.Substring(mark.Start, mark.Length));
        Assert.Equal(hit.ByteOffset, page.Match!.Value.Offset);
        await File.WriteAllTextAsync(_path, before + query + " edit", codec);
        File.SetLastWriteTimeUtc(_path, stamp);
        var changed = await Open();
        Assert.Null(changed.Match);
        Assert.Empty(changed.Highlights);
        Assert.Equal(0, changed.Start);
    }

    private sealed class CancellingLog(CancellationTokenSource cancellation) : MemoryStream(new byte[512 * 1024])
    {
        internal int Reads { get; private set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            Reads++;
            var n = base.Read(buffer, offset, Math.Min(count, 8192));
            cancellation.Cancel();
            return n;
        }
    }

    [Fact]
    public void VerifyingALogRejectsAnInvalidDigestBeforeReadingAndStopsOnCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        using var stream = new CancellingLog(cancellation);
        var invalid = new ContentHit { ByteLength = 4, Sha256 = new string('z', 64) };
        Assert.False(FileInspector.MatchesSearch(stream, invalid, cancellation.Token));
        Assert.Equal(0, stream.Reads);
        var hit = new ContentHit { ByteLength = 4, Sha256 = new string('a', 64) };
        Assert.Throws<OperationCanceledException>(() => FileInspector.MatchesSearch(stream, hit, cancellation.Token));
        Assert.Equal(1, stream.Reads);
        Assert.Equal(0, stream.Position);
        Assert.Throws<OperationCanceledException>(() => FileInspector.MatchesSearch(stream, invalid, cancellation.Token));
        Assert.Equal(1, stream.Reads);
    }

    [Fact]
    public async Task UTF16SkipsUnalignedByteMatchesAndCountsBomInOffsets()
    {
        await File.WriteAllBytesAsync(_path, [0xFF, 0xFE, 0, 65, 0, 0, 65, 0, 66, 0]);
        var page = await Read();
        Assert.Equal(InspectMode.Utf16Le, page.Mode);
        var hit = await FileInspector.FindAsync(_path, page, "A", false, false, null, default);
        Assert.Equal(6, hit.Hit!.Value.Offset);
        var shown = await Read(7, page.Mode);
        Assert.Equal(6, shown.Start);
        Assert.Equal("AB", shown.Display);
    }

    [Fact]
    public async Task HexUsesBytesAndCanFindOverlappingValuesInEitherDirection()
    {
        await File.WriteAllBytesAsync(_path, [0, 0xBA, 0xBA, 0xBA, 2]);
        var binary = await Read();
        var (first, _) = await FileInspector.FindAsync(_path, binary, "ba BA", false, false, null, default);
        Assert.Equal(1L, first!.Value.Offset);
        var shown = await FileInspector.ReadAsync(_path, binary.Mode, first.Value.Offset, default, match: first);
        Assert.Equal(4, shown.Highlights.Length);
        var (second, _) = await FileInspector.FindAsync(_path, shown, "BABA", false, true, null, default);
        Assert.Equal(2L, second!.Value.Offset);
        var last = await FileInspector.ReadAsync(_path, binary.Mode, second.Value.Offset, default, match: second);
        var previous = await FileInspector.FindAsync(_path, last, "BABA", true, true, null, default);
        Assert.Equal(first, previous.Hit);
        await Assert.ThrowsAsync<InvalidDataException>(() => FileInspector.FindAsync(_path, shown, "ZZZ", false, false, null, default));
    }

    [Fact]
    public async Task LastHexPageNeverDropsTrailingBytes()
    {
        var data = new byte[1025];
        data[^1] = 0xFF;
        await File.WriteAllBytesAsync(_path, data);
        var last = await Read(long.MaxValue, InspectMode.Hex);
        Assert.Equal(data.Length, last.End);
        Assert.Contains("000000000400   FF", last.Display);
        var previous = await Read(last.Previous, last.Mode);
        Assert.Equal(previous.End, last.Start);
    }

    [Fact]
    public async Task ReloadDetectsChangesAndFollowingAFileDoesNotBlockWriters()
    {
        await using var writer = new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        await writer.WriteAsync("first"u8.ToArray());
        await writer.FlushAsync();
        var page = await Read();
        await writer.WriteAsync("second"u8.ToArray());
        await writer.FlushAsync();
        await Assert.ThrowsAsync<IOException>(() => FileInspector.ReadAsync(_path, page.Mode, 0, default, page.Version));
        await Assert.ThrowsAsync<IOException>(() => FileInspector.FindAsync(_path, page, "first", false, false, null, default));
        var updated = await FileInspector.ReadAsync(_path, page.Mode, 0, default, tail: true);
        Assert.Equal("firstsecond", updated.Display);
    }

    [Fact]
    public async Task SearchHonorsCancellationAndDoesNotCreateAnyOutput()
    {
        var original = new string('x', 32000);
        await File.WriteAllTextAsync(_path, original);
        var page = await Read();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileInspector.FindAsync(_path,
            page, "q", false, false, null, new CancellationToken(true)));
        Assert.Equal(original, await File.ReadAllTextAsync(_path));
    }
}
