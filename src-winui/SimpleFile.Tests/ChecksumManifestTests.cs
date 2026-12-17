using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class ChecksumManifestTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("sumafile-checksums-");
    private string Root => _folder.FullName;
    private string In(string name) => Path.Combine(Root, name);
    private static string A => new('a', 64);
    public void Dispose() => _folder.Delete(recursive: true);

    private static IReadOnlyList<ChecksumRecord> Parse(string content, ChecksumAlgorithm algorithm = ChecksumAlgorithm.Sha256)
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return ChecksumFormat.Parse(input, algorithm);
    }

    [Fact]
    public void SupportsTextBinaryAndBsdWithUnicodeAndSpaces()
    {
        var rows = Parse($"\ufeff# checksums\r\n{A}  ./sub/a b.txt\n{A} *live\\音楽.mp3\r\nSHA256 (x() · Δ) = {A}");
        Assert.Equal(["sub/a b.txt", "live/音楽.mp3", "x() · Δ"], rows.Select(item => item.Name));
        Assert.All(rows, row => Assert.Equal(A.ToUpperInvariant(), row.Digest));
        Assert.Equal("name", Assert.Single(Parse($"{A}{A}  name", ChecksumAlgorithm.Sha512)).Name);
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData(@"a\..\other")]
    [InlineData(@"C:\temp\outside")]
    [InlineData("C:file")]
    [InlineData("file.txt:stream")]
    [InlineData("//server/share/item")]
    [InlineData(@"\Windows\system.ini")]
    [InlineData("bad//file")]
    [InlineData("name.")]
    [InlineData("dir /file")]
    [InlineData("NUL.txt")]
    [InlineData("COM¹")]
    [InlineData("foo/AUX.log")]
    [InlineData("name\tfile")]
    [InlineData("a/../b")]
    [InlineData("././../b")]
    [InlineData("sub/\u0000file")]
    public void UnsafePathsRejectTheWholeInput(string name) =>
        Assert.Throws<InvalidDataException>(() => Parse($"{A}  good.txt\n{A}  {name}"));

    [Fact]
    public void RejectsEmptyDuplicateMalformedOversizeAndIncorrectAlgorithm()
    {
        Assert.Throws<InvalidDataException>(() => Parse(" "));
        Assert.Throws<InvalidDataException>(() => Parse($"{A}  ./folder/n\n{A} *Folder\\N"));
        Assert.Throws<InvalidDataException>(() => Parse($"{A}z  file"));
        Assert.Throws<InvalidDataException>(() => Parse($"{A}  abc", ChecksumAlgorithm.Sha512));
        Assert.Throws<InvalidDataException>(() => Parse($"{A}  " + new string('a', 33001)));
        using var stream = new MemoryStream([0xff, 0x01, 0x02]);
        Assert.Throws<DecoderFallbackException>(() => ChecksumFormat.Parse(stream, ChecksumAlgorithm.Sha256));
    }

    [Theory]
    [InlineData(ChecksumAlgorithm.Sha256)]
    [InlineData(ChecksumAlgorithm.Sha512)]
    public async Task RoundTripPortableManifestWithIndependentDigestAndStrictInventory(ChecksumAlgorithm algorithm)
    {
        var folder = Directory.CreateDirectory(In("recordings")).FullName;
        var bytes = Encoding.UTF8.GetBytes("a known sample");
        var sample = In(@"recordings\海 clip.txt");
        File.WriteAllBytes(sample, bytes);
        File.WriteAllBytes(In("notes.txt"), []);
        File.WriteAllBytes(In("cover.png"), [1,2,3]);
        var report = await ChecksumManifest.CreateAsync(Root, [In("notes.txt"), folder, sample], "Project files", algorithm);
        Assert.True(report.Success, string.Join(",", report.Items.Select(row => row.Reason)));
        Assert.Equal(2, report.Items.Count);
        Assert.EndsWith(algorithm.Extension(), report.Manifest);
        var expected = Convert.ToHexString(algorithm == ChecksumAlgorithm.Sha256 ?
            SHA256.HashData(bytes) : SHA512.HashData(bytes)).ToLowerInvariant();
        var saved = File.ReadAllText(report.Manifest);
        Assert.Contains($"{expected}  recordings/海 clip.txt\n", saved);
        Assert.DoesNotContain(Root, saved);
        Assert.DoesNotContain('\r', saved);

        var normal = await ChecksumManifest.VerifyAsync(report.Manifest);
        Assert.True(normal.Success);
        Assert.All(normal.Items, row => Assert.Equal(ChecksumStatus.Matched, row.Status));
        var originalTime = File.GetLastWriteTimeUtc(sample);
        bytes[0] ^= 0x01;
        File.WriteAllBytes(sample, bytes);
        File.SetLastWriteTimeUtc(sample, originalTime);
        File.Delete(In("notes.txt"));
        var verify = await ChecksumManifest.VerifyAsync(report.Manifest, includeUnlisted: true);
        Assert.Equal(3, verify.Problems);
        Assert.Equal(ChecksumStatus.Changed, verify.Items.Single(item => item.Name.Contains("海")).Status);
        Assert.Equal(ChecksumStatus.Missing, verify.Items.Single(item => item.Name == "notes.txt").Status);
        Assert.Equal(ChecksumStatus.Unlisted, verify.Items.Single(item => item.Name == "cover.png").Status);
        var export = await verify.ExportAsync(Root);
        using var document = JsonDocument.Parse(File.ReadAllText(export));
        Assert.False(document.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal(3, document.RootElement.GetProperty("results").GetArrayLength());
    }

    [Fact]
    public async Task NoPartialManifestWhenInputMissingOrLocked()
    {
        var file = In("note.txt");
        File.WriteAllText(file, "locked");
        using var held = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var report = await ChecksumManifest.CreateAsync(Root, [file, In("absent")], "list");
        Assert.Equal(2, report.Problems);
        Assert.False(File.Exists(report.Manifest));
        Assert.Equal(["note.txt"], Directory.GetFiles(Root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task RaceForTheOutputDoesNotReplaceAnExistingFile()
    {
        File.WriteAllText(In("source"), "content");
        var output = In("index.sha256");
        var progress = new InlineProgress<ChecksumProgress>(p =>
        {
            if (p.Phase == "Hashing") File.WriteAllText(output, "reserved");
        });
        await Assert.ThrowsAnyAsync<IOException>(() => ChecksumManifest.CreateAsync(Root, [In("source")], "index", progress: progress));
        Assert.Equal("reserved", File.ReadAllText(output));
        Assert.Equal(2, Directory.GetFiles(Root).Length);
    }

    [Fact]
    public async Task LateChangeToAnEarlierFileAndCancellationLeaveNoManifest()
    {
        File.WriteAllText(In("one"), "content");
        File.WriteAllText(In("two"), "more");
        var progress = new InlineProgress<ChecksumProgress>(p =>
        {
            if (p.Phase == "Checking inputs") File.WriteAllText(In("one"), "other");
        });
        var report = await ChecksumManifest.CreateAsync(Root, [In("one"), In("two")], "list", progress: progress);
        Assert.Equal(ChecksumStatus.Changed, report.Items[0].Status);
        Assert.False(File.Exists(report.Manifest));
        using var cts = new CancellationTokenSource();
        var cancel = new InlineProgress<ChecksumProgress>(p => { if (p.Phase == "Hashing") cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ChecksumManifest.CreateAsync(Root, [In("one")], "list",
            progress: cancel, token: cts.Token));
        Assert.False(File.Exists(report.Manifest));
        Assert.Equal(2, Directory.GetFiles(Root).Length);
    }

    [Fact]
    public async Task RejectsSelfTargetsOutsideSelectionAndUnsafeOutputNames()
    {
        var manifest = In("self.sha256");
        File.WriteAllText(manifest, $"{A}  self.sha256");
        await Assert.ThrowsAsync<InvalidDataException>(() => ChecksumManifest.VerifyAsync(manifest));
        await Assert.ThrowsAsync<InvalidDataException>(() => ChecksumManifest.CreateAsync(Root, [Path.GetDirectoryName(Root)!], "out"));
        await Assert.ThrowsAsync<InvalidDataException>(() => ChecksumManifest.CreateAsync(Root, [manifest], @"..\out"));
        Assert.Throws<InvalidDataException>(() => ChecksumFormat.OutputName("NUL", ChecksumAlgorithm.Sha512));
        Assert.Equal("report.sha512", ChecksumFormat.OutputName("report.sha256", ChecksumAlgorithm.Sha512));
        Assert.Equal("report.sha256", ChecksumFormat.OutputName("report.sha256", ChecksumAlgorithm.Sha256));
    }
}
