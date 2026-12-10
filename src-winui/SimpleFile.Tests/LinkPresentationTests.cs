using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class LinkPresentationTests
{
    [Theory]
    [InlineData("symbolic-file", "Symbolic link to a file")]
    [InlineData("symbolic-folder", "Symbolic link to a folder")]
    [InlineData("junction", "Junction")]
    [InlineData("mount-point", "Drive mounted here")]
    [InlineData(null, "")]
    [InlineData("hard", "")]
    public void KindLabel_NamesEachKind(string? kind, string label)
    {
        Assert.Equal(label, LinkPresentation.KindLabel(kind));
    }
}
