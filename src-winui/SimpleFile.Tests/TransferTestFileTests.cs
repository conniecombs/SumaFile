using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class TransferTestFileTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sf-generated-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void OnlyTheVerifiedCopyAndItsGeneratedSourceAreRetired()
    {
        if (!OperatingSystem.IsWindows()) return;
        var input = TransferTestFile.Generate(_root, "original", 1024 * 1024 + 1);
        var target = Path.Combine(_root, "copy");
        var neighbor = Path.Combine(_root, "unrelated");
        File.Copy(input.Source, target);
        File.Copy(input.Source, neighbor);
        input.RetireCopy(target, FileRevision.Read(target));
        Assert.False(File.Exists(target));
        Assert.True(File.Exists(input.Source));
        input.RetireSource();
        Assert.False(File.Exists(input.Source));
        Assert.True(File.Exists(neighbor));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("target")]
    [InlineData("stream")]
    [InlineData("contents")]
    [InlineData("same-file")]
    public void RetirementPreservesChangedOrUnownedFiles(string change)
    {
        if (!OperatingSystem.IsWindows()) return;
        var input = TransferTestFile.Generate(_root, "original", 4096);
        var target = Path.Combine(_root, "copy");
        File.Copy(input.Source, target);
        var published = FileRevision.Read(target);
        if (change is "target" or "source")
        {
            var file = change == "source" ? input.Source : target;
            File.Move(file, file + ".saved");
            File.Copy(file + ".saved", file);
        }
        if (change == "stream") File.WriteAllText(target + ":note", "new stream");
        if (change == "contents") File.WriteAllBytes(target, new byte[4096]);
        if (change is "stream" or "contents") published = FileRevision.Read(target);
        if (change == "same-file") (target, published) = (input.Source, input.Revision);
        Assert.NotNull(Record.Exception(() => input.RetireCopy(target, published)));
        if (change == "source") Assert.NotNull(Record.Exception(input.RetireSource));
        Assert.True(File.Exists(input.Source));
        Assert.True(File.Exists(target));
        if (change == "stream") Assert.Equal("new stream", File.ReadAllText(target + ":note"));
    }
}
