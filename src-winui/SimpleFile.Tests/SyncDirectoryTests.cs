using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class SyncDirectoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sync-directory-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void LocalAndProviderListingsReadEveryNameAndAgreeAcrossBufferBoundaries()
    {
        for (var i = 0; i < 1850; i++)
        {
            var path = Path.Combine(_root, $"photo-{i:0000} été αβ 🌷.jpg");
            File.WriteAllText(path, new string('x', i % 97));
            if (i % 11 == 0) File.SetAttributes(path, FileAttributes.Hidden);
        }
        Directory.CreateDirectory(Path.Combine(_root, new string('w', 240)));
        File.WriteAllText(Path.Combine(_root, "q"), "one character");
        var reference = SyncDirectory.Read(_root, local: false).ToDictionary(entry => entry.Name, StringComparer.Ordinal);
        Assert.Equal(1852, reference.Count);
        foreach (var found in SyncDirectory.Read(_root, local: true))
        {
            Assert.True(reference.Remove(found.Name, out var expected), found.Name);
            Assert.Equal(expected.Attributes, found.Attributes);
            Assert.Equal(expected.Stamp(_root), found.Stamp(_root));
            if (found.Stamp(_root).Kind != SyncEntryKind.File) continue;
            Assert.NotEqual(0, found.Changed);
            Assert.Equal(FileRevision.ChangeTime(Path.Combine(_root, found.Name)), found.Changed);
        }
        Assert.Empty(reference);
    }

    [Fact]
    public void EmptyAndAbandonedListingsReleaseTheDirectoryHandle()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "first")).FullName;
        Assert.Empty(SyncDirectory.Read(folder, local: true));
        File.WriteAllText(Path.Combine(folder, "only.txt"), "one item");
        Assert.Equal("only.txt", SyncDirectory.Read(folder, local: true).First().Name);
        Directory.Move(folder, Path.Combine(_root, "replacement"));
        Assert.ThrowsAny<IOException>(() => SyncDirectory.Read(folder, local: true).ToArray());
    }
}
