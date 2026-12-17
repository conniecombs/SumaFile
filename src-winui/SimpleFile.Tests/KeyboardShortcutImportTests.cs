using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public class KeyboardShortcutImportTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{broken")]
    [InlineData("""{"format":"sumafile.shortcuts","version":2,"overrides":{}}""")]
    [InlineData("""{"format":"unknown","version":1,"overrides":{}}""")]
    [InlineData("""{"format":"sumafile.shortcuts","version":1,"version":1,"overrides":{}}""")]
    [InlineData("""{"format":"sumafile.shortcuts","version":1,"overrides":[]}""")]
    [InlineData("""{"format":"sumafile.shortcuts","version":"1","overrides":{}}""")]
    [InlineData("""{"overrides":{}}""")]
    [InlineData("""{"missing.command":[]}""")]
    [InlineData("""{"tabs.jump":[]}""")]
    [InlineData("""{"file.rename":"FakeKey"}""")]
    [InlineData("""{"file.rename":["Ctrl+R",false]}""")]
    [InlineData("""{"file.rename":["Ctrl+R",null]}""")]
    [InlineData("""{"file.rename":[],"file.rename":["Ctrl+R"]}""")]
    [InlineData("""{"file.rename":["Ctrl+2"]}""")]
    [InlineData("""{"file.rename":["Escape"]}""")]
    [InlineData("""{"file.rename":[""]}""")]
    public void DamagedAndUnsupportedFilesCannotClearTheEditor(string? value)
        => Assert.Throws<InvalidDataException>(() => KeyboardShortcutExportDocument.FromJson(value));

    [Fact]
    public void FileSizeIsBoundedBeforeParsing()
    {
        var json = new string(' ', KeyboardShortcutExportDocument.MaxLength) + "{}";
        Assert.Throws<InvalidDataException>(() => KeyboardShortcutExportDocument.FromJson(json));
    }

    [Fact]
    public void RawLegacyMapsAndExplicitlyEmptyAssignmentsRemainSupported()
    {
        var overrides = KeyboardShortcutExportDocument.FromJson("""{"file.rename":"F2; Ctrl+R","tabs.close":[]}""");
        Assert.Equal(["F2", "Ctrl+R"], overrides["file.rename"]);
        Assert.Empty(overrides["tabs.close"]);
        Assert.Empty(KeyboardShortcutExportDocument.FromJson(KeyboardShortcutExportDocument.ToJson(null)));
        Assert.Empty(KeyboardShortcutMap.ReadOverridesJson("damaged"));
    }
}
