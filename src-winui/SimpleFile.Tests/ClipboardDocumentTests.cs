using System.Text;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ClipboardDocumentTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sf-clipboard-").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void SavesExactlyTheBytesPreviewedForEveryTextFormat()
    {
        const string original = "Café 🌐\r\nβ\n2\r3\u2028one\r\n";
        var doc = ClipboardDocument.Text(original);
        Assert.Equal("4 lines", doc.Summary);
        foreach (var format in Enum.GetValues<DocumentEncoding>())
        foreach (var endings in Enum.GetValues<DocumentBreaks>())
        {
            var expected = endings switch
            {
                DocumentBreaks.Windows => "Café 🌐\r\nβ\r\n2\r\n3\u2028one\r\n",
                DocumentBreaks.Unix => "Café 🌐\nβ\n2\n3\u2028one\n",
                _ => original,
            };
            Encoding encoding = format == DocumentEncoding.Utf16 ? Encoding.Unicode : new UTF8Encoding(format == DocumentEncoding.Utf8Bom);
            byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(expected)];
            var saved = doc.Save(_root, $"{format}-{endings}", format, endings);
            Assert.Equal(bytes.Length, doc.Size(format, endings));
            Assert.Equal(bytes, File.ReadAllBytes(saved.Path));
            Assert.NotEmpty(saved.Revision);
            FileRevision.Require(saved.Path, saved.Revision);
            File.AppendAllText(saved.Path, "edited");
            Assert.Throws<IOException>(() => FileRevision.Require(saved.Path, saved.Revision));
        }
    }

    [Fact]
    public void PathsAreSavedAsPathsWithoutOpeningFilesOrChangingTheSource()
    {
        var paths = ClipboardDocument.Paths([@"C:\First", @"C:\first", @"C:\First", @"\\offline\work\é.txt"]);
        Assert.Equal("3 file paths", paths.Summary);
        Assert.Equal("C:\\First\r\nC:\\first\r\n\\\\offline\\work\\é.txt", paths.Preview);
        Assert.Equal("Notes.md", paths.FileName("Notes.md"));
        Assert.Equal("Notes.txt", paths.FileName("Notes"));
    }

    [Fact]
    public void PreviewHasBoundedLengthWithoutSplittingSurrogatePairs()
    {
        var text = new string('X', 1799) + "📌" + new string(' ', 300);
        var doc = ClipboardDocument.Text(text);
        Assert.Equal(new string('X', 1799) + "\n…", doc.Preview);
        Assert.Equal(text, File.ReadAllText(doc.Save(_root, "all", default, default).Path));
    }

    [Fact]
    public void DoesNotPublishOrOverwriteOnCancellationOrCollision()
    {
        var doc = ClipboardDocument.Text("secret");
        var file = Path.Combine(_root, "previous.txt");
        File.WriteAllText(file, "original");
        Assert.Throws<IOException>(() => doc.Save(_root, "previous", default, default));
        Assert.Equal("original", File.ReadAllText(file));
        Assert.ThrowsAny<OperationCanceledException>(() => doc.Save(_root, "cancelled", default, default, new(true)));
        Assert.Throws<IOException>(() => NewReport.PublishDocument(file + ".new", stream =>
        {
            stream.WriteByte(1);
            File.WriteAllText(file + ".new", "other");
        }, default));
        Assert.Equal("other", File.ReadAllText(file + ".new"));
        Assert.Equal(2, Directory.EnumerateFileSystemEntries(_root).Count());
    }

    [Theory]
    [InlineData("")]
    [InlineData("..")]
    [InlineData("name.")]
    [InlineData("name ")]
    [InlineData("a/b.txt")]
    [InlineData("..\\some.txt")]
    [InlineData("NUL.log")]
    [InlineData("COM².xyz")]
    [InlineData("f:stream")]
    public void RejectsUnsafeNames(string input) =>
        Assert.Throws<InvalidDataException>(() => ClipboardDocument.Text("abc").FileName(input));

    [Fact]
    public void ImageNameAndAllocationAreBounded()
    {
        var doc = ClipboardDocument.Image([1, 2], 1, 2);
        Assert.Throws<InvalidDataException>(() => doc.FileName("shot.jpg"));
        Assert.Equal("shot.png", doc.FileName("shot"));
        Assert.Equal(2, doc.Size(DocumentEncoding.Utf8Bom, DocumentBreaks.Windows));
        Assert.Throws<InvalidDataException>(() => ClipboardDocument.RequireImageSize(100_000, 10, 1));
        Assert.Throws<InvalidDataException>(() => ClipboardDocument.RequireImageSize(8_000, 8_000, 1));
        Assert.Throws<InvalidDataException>(() => ClipboardDocument.RequireImageSize(10, 10, 1L << 32));
        Assert.Throws<InvalidDataException>(() => ClipboardDocument.Text("bad\0text"));
    }
}
