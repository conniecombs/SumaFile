using System.Buffers.Binary;
using SimpleFile.Ipc;
using SimpleFile.PluginHost.Manifest;
using Xunit;

namespace SimpleFile.Tests;

/// <summary>
/// Many inputs nobody thought of, for what the app reads from outside itself: the binary frames of the file
/// service's pipe, and the manifest a plugin's author wrote. Each input is made from its case's number, so every
/// run makes the same ones, and a failure names its case and happens again when the test is run again.
/// </summary>
public class BoundaryFuzzTests
{
    /// <summary>A source of numbers that is the same for the same seed (SplitMix64, as the Rust tests have it).</summary>
    private sealed class Seeded(ulong seed)
    {
        private ulong _state = unchecked(seed * 0x9e3779b97f4a7c15UL) ^ 0xd1b54a32d192ed03UL;

        public ulong Next()
        {
            unchecked
            {
                _state += 0x9e3779b97f4a7c15UL;
                var mixed = _state;
                mixed = (mixed ^ (mixed >> 30)) * 0xbf58476d1ce4e5b9UL;
                mixed = (mixed ^ (mixed >> 27)) * 0x94d049bb133111ebUL;
                return mixed ^ (mixed >> 31);
            }
        }

        public int Below(int end) => end <= 0 ? 0 : (int)(Next() % (ulong)end);

        public byte[] Bytes(int length)
        {
            var bytes = new byte[length];
            for (var index = 0; index < length; index++) bytes[index] = (byte)Next();
            return bytes;
        }
    }

    /// <summary>
    /// How many times the usual number of cases, by what the environment variable SUMAFILE_FUZZ_CASES holds: a
    /// whole number from 1 to 1000. A run of CI that asks for a deeper test sets it (the option "Tests with
    /// made-up input"). Anything else, and nothing, is once: a setting nobody can read must not make the tests
    /// make no cases.
    /// </summary>
    internal static ulong Times(string? setting) =>
        ulong.TryParse(setting?.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var times)
        && times is >= 1 and <= 1000
            ? times
            : 1;

    /// <summary><paramref name="usual"/> cases, times what was asked for. The first of them are the usual ones.</summary>
    private static ulong Cases(ulong usual) => usual * Times(Environment.GetEnvironmentVariable("SUMAFILE_FUZZ_CASES"));

    [Theory]
    [InlineData(null, 1ul)]
    [InlineData("1", 1ul)]
    [InlineData("20", 20ul)]
    [InlineData(" 100\n", 100ul)]
    [InlineData("1000", 1000ul)]
    [InlineData("", 1ul)]
    [InlineData("0", 1ul)]
    [InlineData("-3", 1ul)]
    [InlineData("1001", 1ul)]
    [InlineData("2.5", 1ul)]
    [InlineData("many", 1ul)]
    public void TheNumberOfCasesIsTheUsualOneTimesWhatWasAskedFor(string? setting, ulong expected)
    {
        Assert.Equal(expected, Times(setting));
    }

    /// <summary>
    /// <paramref name="bytes"/> with one to four changes of the kinds a message or a file suffers: an end cut off,
    /// a bit changed, a run of bytes removed, inserted or written twice, and bytes that were never the writer's.
    /// </summary>
    private static byte[] Mutate(Seeded random, byte[] bytes)
    {
        var changed = bytes.ToList();
        var changes = 1 + random.Below(4);
        for (var change = 0; change < changes; change++)
        {
            var at = random.Below(changed.Count + 1);
            var run = 1 + random.Below(24);
            var end = Math.Min(at + run, changed.Count);
            switch (random.Below(6))
            {
                case 0:
                    changed.RemoveRange(at, changed.Count - at);
                    break;
                case 1:
                    if (at < changed.Count) changed[at] ^= (byte)(1 << random.Below(8));
                    break;
                case 2:
                    changed.RemoveRange(at, end - at);
                    break;
                case 3:
                    changed.InsertRange(at, random.Bytes(run));
                    break;
                case 4:
                    changed.InsertRange(at, changed.GetRange(at, end - at));
                    break;
                default:
                    var others = "{}[]\":,\n\\ 0aZ\u00ff\0"u8;
                    for (var index = at; index < end; index++) changed[index] = others[random.Below(others.Length)];
                    break;
            }
        }

        return [.. changed];
    }

    private static byte[] Frame(byte tag, byte[] body) =>
        [.. "SFB1"u8, Protocol.BinaryFrameVersion, tag, .. body];

    /// <summary>
    /// What decoding <paramref name="frame"/> came to, and how many bytes it made room for on the way. A frame
    /// that is not one is refused with an InvalidOperationException; any other exception fails the test.
    /// </summary>
    private static (string Outcome, long Allocated) Decode(byte[] frame)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        string outcome;
        try
        {
            outcome = BinaryFrameCodec.TryDecode(frame, out _) ? "decoded" : "not binary";
        }
        catch (InvalidOperationException refused)
        {
            outcome = "refused: " + refused.Message;
        }

        return (outcome, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    /// <summary>
    /// A frame says how many entries it holds before it holds them. One that claims millions and ends there is
    /// refused before room is made for them: a few damaged bytes must not make the app ask for gigabytes.
    /// </summary>
    [Fact]
    public void AFrameThatClaimsMoreEntriesThanItHoldsIsRefusedBeforeRoomIsMadeForThem()
    {
        const int claimed = 8_000_000;
        // Each frame as its encoder writes it with no entries, and where its count of entries is from its end.
        (string Name, byte[] Frame, int CountFromEnd)[] frames =
        [
            ("search results", BinaryFrameCodec.EncodeSearchResultsResult(7, []), 4),
            ("thumbnails", BinaryFrameCodec.EncodeThumbnailResultsResult(7, []), 4),
            ("a folder's listing", BinaryFrameCodec.EncodeDirectoryListingResult(7, new DirectoryListing { Path = @"C:\x", Entries = [] }), 5),
        ];
        foreach (var (name, empty, countFromEnd) in frames)
        {
            Assert.Equal("decoded", Decode(empty).Outcome);
            var count = empty.AsSpan(empty.Length - countFromEnd, 4);
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(count));
            BinaryPrimitives.WriteUInt32LittleEndian(count, claimed);

            var (outcome, allocated) = Decode(empty);

            Assert.StartsWith("refused: ", outcome);
            Assert.True(allocated < 256 * 1024, $"A frame of {empty.Length} bytes for {name} that claims {claimed:N0} entries made the reader ask for {allocated:N0} bytes");
        }
    }

    /// <summary>
    /// Whatever bytes follow a frame's tag, they are decoded or refused as a frame that is not one, and the room
    /// made for them is in proportion to their length.
    /// </summary>
    [Fact]
    public void AnyBytesAfterAFramesTagAreDecodedOrRefusedInProportionToTheirLength()
    {
        // Refused by a reader that had begun on the frame's fields, not at its tag: were there none, the test's
        // frames would not reach what it is about.
        var (refused, withinAReader) = (0, 0);
        for (ulong number = 0; number < Cases(6000); number++)
        {
            var random = new Seeded(number);
            // The tags there are, and some there are not.
            var tag = (byte)random.Below(14);
            var frame = Frame(tag, random.Bytes(random.Below(96)));
            var (outcome, allocated) = Decode(frame);
            Assert.True(allocated <= 64 * 1024 + 64L * frame.Length, $"Case {number}: {frame.Length} bytes with tag {tag} made the reader ask for {allocated:N0} bytes ({outcome})");
            if (outcome.StartsWith("refused", StringComparison.Ordinal)) refused++;
            if (outcome.Contains("truncated", StringComparison.Ordinal)
                || outcome.Contains("count", StringComparison.Ordinal)
                || outcome.Contains("trailing", StringComparison.Ordinal)
                || outcome == "decoded")
            {
                withinAReader++;
            }
        }

        Assert.True(refused > 4000, $"{refused} of {Cases(6000)} were refused");
        Assert.True(withinAReader > 3000, $"Only {withinAReader} of {Cases(6000)} random frames got as far as a reader of their fields");
    }

    /// <summary>
    /// A frame as the service writes it, with bytes changed, cut off, inserted and repeated, is decoded or
    /// refused, and makes the reader ask for no more than its length warrants.
    /// </summary>
    [Fact]
    public void ADamagedFrameIsDecodedOrRefusedInProportionToItsLength()
    {
        var entry = new FileEntry { Name = "holiday.jpg", Path = @"C:\Photos\holiday.jpg", Size = 12345, Modified = "2026-12-09T10:00:00Z" };
        byte[][] written =
        [
            BinaryFrameCodec.EncodeThumbnailResult(7, [1, 2, 3, 4, 5, 6, 7, 8]),
            BinaryFrameCodec.EncodeSearchResultsResult(8, [new SearchResult { Path = @"C:\Photos\holiday.jpg", Name = "holiday.jpg" }, new SearchResult { Path = @"C:\a", Name = "a" }]),
            BinaryFrameCodec.EncodeDirectoryListingResult(9, new DirectoryListing { Path = @"C:\Photos", Entries = [entry, entry] }),
            BinaryFrameCodec.EncodeListingViewPage(10, new ListingViewPage { ViewId = "view", Path = @"C:\Photos", Total = 2, Entries = [entry, entry] }),
            BinaryFrameCodec.EncodeThumbnailResultsResult(11, [new ThumbnailResult { Path = @"C:\Photos\holiday.jpg", Data = [9, 9, 9] }]),
            BinaryFrameCodec.EncodeProgressUpdate(new ProgressUpdate()),
            BinaryFrameCodec.EncodeFileChange(new FileChangeEvent()),
        ];
        foreach (var frame in written) Assert.Equal("decoded", Decode(frame).Outcome);

        var (decoded, refused) = (0, 0);
        for (ulong number = 0; number < Cases(4000); number++)
        {
            var random = new Seeded(number);
            var frame = Mutate(random, written[random.Below(written.Length)]);
            var (outcome, allocated) = Decode(frame);
            Assert.True(allocated <= 64 * 1024 + 64L * frame.Length, $"Case {number}: a damaged frame of {frame.Length} bytes made the reader ask for {allocated:N0} bytes ({outcome})");
            if (outcome == "decoded") decoded++;
            else if (outcome.StartsWith("refused", StringComparison.Ordinal)) refused++;
        }

        Assert.True(decoded > 100 && refused > 1000, $"{decoded} decoded and {refused} refused of {Cases(4000)}");
    }

    private const string Manifest = """
    {
      "id": "com.example.hello",
      "name": "Hello",
      "version": "1.2.3",
      "publisher": { "name": "Example", "url": "https://example.com", "publicKey": "abc" },
      "sdkVersion": "1.0.0",
      "ui": { "assembly": "Hello.dll", "entryType": "Hello.Plugin" },
      "backend": { "executable": "hello.exe", "args": ["--x"], "activateOn": "startup", "acceptsMultipleClients": true },
      "contributions": {
        "commands": [
          { "id": "greet", "label": "Greet", "group": "hello", "shortcut": "Ctrl+G" },
          { "id": "wave", "label": "Wave", "group": "hello" }
        ],
        "contextMenu": [
          { "group": "hello", "items": [ { "command": "greet", "label": "Greet", "when": "singleFile" } ] }
        ],
        "toolbar": [ { "command": "greet", "label": "Greet", "glyph": "E70F", "placement": "primary" } ],
        "archiveFormats": [
          { "extension": ".hello", "canList": true, "canExtract": true, "canCreate": false, "canModify": false, "engineName": "hello" }
        ]
      },
      "settings": [
        { "key": "volume", "type": "integer", "label": "Volume", "default": 5 },
        { "key": "mode", "type": "enum", "label": "Mode", "options": ["a", "b"], "default": "a" }
      ],
      "permissions": ["fs.read"]
    }
    """;

    /// <summary>
    /// A plugin's manifest is written by somebody else. Damaged anywhere, it is read without an exception: it is a
    /// manifest, or it has errors that say why it is not, never both and never neither.
    /// </summary>
    [Fact]
    public void ADamagedManifestIsAManifestOrHasErrors()
    {
        var whole = PluginManifestReader.Read(Manifest, "com.example.hello");
        Assert.NotNull(whole.Manifest);
        Assert.Empty(whole.Errors);

        var bytes = System.Text.Encoding.UTF8.GetBytes(Manifest);
        var (read, refused) = (0, 0);
        for (ulong number = 0; number < Cases(4000); number++)
        {
            var random = new Seeded(number);
            var text = System.Text.Encoding.UTF8.GetString(Mutate(random, bytes));
            var folder = random.Below(4) == 0 ? "another.folder" : "com.example.hello";

            var result = PluginManifestReader.Read(text, folder);

            Assert.True((result.Manifest is null) != (result.Errors.Count == 0), $"Case {number}: a manifest {(result.Manifest is null ? "was not read" : "was read")} with {result.Errors.Count} errors");
            if (result.Manifest is null) refused++;
            else read++;
        }

        Assert.True(read > 20 && refused > 2000, $"{read} read and {refused} refused of {Cases(4000)}");
    }
}
