using System.Security.Cryptography;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FilePartsTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("sf-parts-").FullName;
    public void Dispose() => Directory.Delete(_folder, recursive: true);
    private string PathOf(string name) => Path.Combine(_folder, name);
    private FilePartsDestination Out(string name) => FilePartsDestination.Prepare(_folder, name);
    private FilePartsPlan Source(long size = 7, string name = "旅行 2026.bin")
    {
        var path = PathOf(name);
        File.WriteAllText(path, "April 🌻 12\nMay 2026\n");
        return FilePartsPlan.Split(path, size);
    }
    private static FilePartsResult Run(FilePartsPlan plan, FilePartsDestination? target = null,
        string? expected = null, bool allow = false) => new FileParts(plan, null, default).Run(target, allow, expected);
    private FilePartsPlan Split()
    {
        var plan = Source();
        Run(plan, Out(plan.SuggestedName));
        return FilePartsPlan.Inspect(Path.Combine(PathOf(plan.SuggestedName), plan.PartName(0)), default);
    }

    [Theory]
    [InlineData(0, 512, 1)]
    [InlineData(1, 512, 1)]
    [InlineData(20, 5, 4)]
    [InlineData(22, 5, 5)]
    [InlineData(2089512, 1050000, 2)]
    public void SplitCheckAndJoinRoundTrip(int length, int size, int parts)
    {
        var source = PathOf("Review 🚄.dat");
        var bytes = new byte[length];
        new Random(253).NextBytes(bytes);
        File.WriteAllBytes(source, bytes);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var plan = FilePartsPlan.Split(source, size);
        Assert.Equal(parts, plan.Count);
        var split = Run(plan, Out(plan.SuggestedName));
        Assert.Equal(digest, split.Sha256);
        Assert.Equal(parts + 1, Directory.EnumerateFiles(split.Output!).Count());
        var manifest = Path.Combine(split.Output!, plan.Name + PartManifest.Extension);
        var check = FilePartsPlan.Inspect(manifest, default);
        Assert.Equal(digest, Run(check).Sha256);
        var join = FilePartsPlan.Inspect(check.Inputs[^1].Path, default);
        var result = Run(join, Out("merged.avi"), digest.ToUpperInvariant());
        Assert.NotEmpty(result.Revision!);
        Assert.Equal(digest, result.Sha256);
        Assert.Equal(bytes, File.ReadAllBytes(result.Output!));
        Assert.Equal(bytes, File.ReadAllBytes(source));
        Assert.Empty(Directory.EnumerateDirectories(_folder, ".sumafile-*"));
    }

    [Fact]
    public void DetectsCorruptPartAndNamesItWithoutPublishing()
    {
        var plan = Split();
        var original = File.ReadAllBytes(PathOf(plan.Name));
        var item = plan.Inputs[1].Path;
        var written = File.GetLastWriteTimeUtc(item);
        var bytes = File.ReadAllBytes(item);
        bytes[0] ^= 1;
        File.WriteAllBytes(item, bytes);

        // A same-length rewrite can land in the same filesystem clock tick as the split.
        File.SetLastWriteTimeUtc(item, written.AddMinutes(1));
        Assert.NotEqual(plan.Inputs[1].Revision, FileRevision.Read(item));
        var stale = Assert.Throws<IOException>(() => Run(plan, Out("stale.bin")));
        Assert.Contains(plan.PartName(1), stale.Message);

        // Inspect again so the revision matches but the manifest still describes the original bytes.
        var current = FilePartsPlan.Inspect(item, default);
        var error = Assert.Throws<InvalidDataException>(() => Run(current, Out("corrupt.bin")));
        Assert.Contains("SHA-256", error.Message);
        Assert.Contains(plan.PartName(1), error.Message);
        Assert.Equal(original, File.ReadAllBytes(PathOf(plan.Name)));
        Assert.Equal(bytes, File.ReadAllBytes(item));
        Assert.Equal(PathExistence.Missing, NativePath.Existence(PathOf("corrupt.bin")));
        Assert.Equal(PathExistence.Missing, NativePath.Existence(PathOf("stale.bin")));
        Assert.Empty(Directory.EnumerateDirectories(_folder, ".sumafile-*"));
    }

    [Fact]
    public void RawSetRequiresConfirmationOrAnIndependentHash()
    {
        var plan = Split();
        File.Delete(plan.Manifest!.Path);
        Assert.Throws<IOException>(() => Run(plan));
        var raw = FilePartsPlan.Inspect(plan.Inputs[0].Path, default);
        Assert.False(raw.VerifiedSet);
        Assert.Equal(plan.Digest, Run(raw).Sha256);
        var target = Out("combined.bin");
        Assert.Throws<InvalidDataException>(() => Run(raw, target));
        Assert.Throws<InvalidDataException>(() => Run(raw, target, new string('0', 64), allow: true));
        Assert.False(File.Exists(target.Output));
        Assert.Equal(plan.Digest, Run(raw, target, plan.Digest).Sha256);
        Assert.Equal(plan.Digest, Run(raw, Out("confirmed"), allow: true).Sha256);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("traversal")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("invalid")]
    [InlineData("bigger")]
    public void BadSetsNeverFallBackToAnUnverifiedJoin(string problem)
    {
        var plan = Split();
        var file = plan.Manifest!.Path;
        var text = File.ReadAllText(file);
        switch (problem)
        {
            case "duplicate": File.WriteAllText(file, text.Insert(1, "\"length\":0,")); break;
            case "traversal": File.WriteAllText(file, text.Replace("\"name\": \"", "\"name\": \"../")); break;
            case "missing": File.Delete(plan.Inputs[^1].Path); break;
            case "extra": File.WriteAllText(Path.Combine(Path.GetDirectoryName(file)!, plan.Name + ".007"), "extra"); break;
            case "invalid": File.WriteAllText(file, "{}"); break;
            case "bigger": File.AppendAllText(plan.Inputs[^1].Path, "too long"); break;
        }
        Assert.Throws<InvalidDataException>(() => FilePartsPlan.Inspect(plan.Inputs[0].Path, default));
    }

    [Fact]
    public void PlainSetsRejectAGapOrAmbiguousNumber()
    {
        var plan = Split();
        File.Delete(plan.Manifest!.Path);
        var first = plan.Inputs[0].Path;
        File.WriteAllText(first[..^3] + "0001", "ambiguous");
        Assert.Throws<InvalidDataException>(() => FilePartsPlan.Inspect(first, default));
        File.Delete(first[..^3] + "0001");
        File.Delete(plan.Inputs[1].Path);
        Assert.Throws<InvalidDataException>(() => FilePartsPlan.Inspect(first, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CancellationPreservesSourceAndDestination(bool split)
    {
        var plan = split ? Source() : Split();
        var target = Out("cancelled");
        using var cancel = new CancellationTokenSource();
        var progress = new OnProgress(_ => cancel.Cancel());
        Assert.Throws<OperationCanceledException>(() => new FileParts(plan, progress, cancel.Token).Run(target));
        Assert.Equal(PathExistence.Missing, NativePath.Existence(target.Output));
        Assert.True(File.Exists(PathOf(plan.Name)));
        Assert.Empty(Directory.EnumerateDirectories(_folder, ".sumafile-*"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANewDestinationWinsARaceEvenAfterCopyBegins(bool split)
    {
        var plan = split ? Source() : Split();
        var target = Out("occupied");
        var progress = new OnProgress(_ => File.WriteAllText(target.Output, "Keep me"));
        Assert.ThrowsAny<IOException>(() => new FileParts(plan, progress, default).Run(target));
        Assert.Equal("Keep me", File.ReadAllText(target.Output));
        Assert.Empty(Directory.EnumerateDirectories(_folder, ".sumafile-*"));
    }

    [Fact]
    public void OtherFilesAddedToStageAreNeverPublishedOrRemoved()
    {
        var plan = Source();
        var target = Out("set");
        string other = "";
        var progress = new OnProgress(_ =>
        {
            other = Path.Combine(Directory.EnumerateDirectories(_folder, ".sumafile-*").Single(), "extra");
            File.WriteAllText(other, "Keep");
        });
        Assert.Throws<IOException>(() => new FileParts(plan, progress, default).Run(target));
        Assert.Equal("Keep", File.ReadAllText(other));
        Assert.Single(Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(other)!));
        Assert.False(Directory.Exists(target.Output));
    }

    [Fact]
    public void ReplacedDirectoryAndChangedInputAreRejected()
    {
        var plan = Source();
        var folder = Directory.CreateDirectory(PathOf("drop")).FullName;
        var target = FilePartsDestination.Prepare(folder, "new");
        Directory.Move(folder, PathOf("gone"));
        Directory.CreateDirectory(folder);
        Assert.Throws<IOException>(() => Run(plan, target));
        File.AppendAllText(PathOf(plan.Name), "extra");
        Assert.Throws<IOException>(() => Run(plan, Out("late")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(folder));
        Assert.Empty(Directory.EnumerateDirectories(_folder, ".sumafile-*"));
    }

    [Fact]
    public void PartNumberingAndSizeMathNeverOverflow()
    {
        Assert.Equal(1, FilePartsPlan.CountFor(long.MaxValue, long.MaxValue));
        Assert.Equal(2, FilePartsPlan.CountFor(long.MaxValue, long.MaxValue - 1));
        Assert.Throws<InvalidDataException>(() => FilePartsPlan.CountFor(0, 0));
        Assert.Throws<InvalidDataException>(() => FilePartsPlan.CountFor(10000, 1));
        var plan = Source() with { Count = 1000 };
        Assert.EndsWith(".0001", plan.PartName(0));
        Assert.EndsWith(".1000", plan.PartName(999));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a:b")]
    [InlineData("..")]
    [InlineData("aux.txt")]
    [InlineData("gone\u202ecod.exe")]
    public void RefuseNonLeafNames(string value) =>
        Assert.Throws<InvalidDataException>(() => Out(value));

    private sealed class OnProgress(Action<FilePartsProgress> action) : IProgress<FilePartsProgress>
    {
        public void Report(FilePartsProgress value) => action(value);
    }
}
