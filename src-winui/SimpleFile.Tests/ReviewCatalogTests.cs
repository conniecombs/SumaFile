using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed class ReviewCatalogTests
{
    private const string Share = @"\\offline.invalid\media\Roses.jpg";
    private const string Note = "Crop for print\nCafé ● ©";
    private static readonly Tag Green = new() { Id = 77, Name = "Approved", Color = "#0D9488" };
    private static readonly Tag Next = new() { Id = 1, Name = "Next up", Color = "#000000" };

    private static ReviewCatalog Source()
    {
        var notes = new AnnotationIndex(4,
        [
            new() { Path = Share, Rating = 5, Note = Note },
            new() { Path = @"X:\Garden.jpg", Rating = 4 },
            new() { Path = @"C:\Notes\Important.txt", Note = "draft" },
        ]);
        return new(notes, new Dictionary<string, Tag[]>(StringComparer.OrdinalIgnoreCase)
        {
            [Share.ToLowerInvariant()] = [Green, Next],
            [@"D:\Unplugged\Item"] = [Next],
        }, default);
    }

    [Fact]
    public void OfflineAndUnratedPathsAreMergedOnceAndCanBeFilteredWithoutTouchingDisk()
    {
        var catalog = Source();
        Assert.Equal(4, catalog.Count);
        var all = catalog.Find("", 0, null, false, default);
        Assert.Equal([5, 4, 0, 0], all.Select(row => row.Rating));
        Assert.Equal("★★★★★", all[0].Stars);
        Assert.Equal("Approved, Next up", all[0].Labels);
        Assert.Equal("Crop for print Café ● ©", all[0].Summary);
        Assert.Equal(Share, Assert.Single(catalog.Find(" CAFÉ ", 4, Green.Id, true, default)).Path);
        Assert.Equal(2, catalog.Find("next up", 0, null, false, default).Length);
        Assert.Equal(2, catalog.Find("", 0, null, true, default).Length);
        Assert.Equal("Garden.jpg", Assert.Single(catalog.Find("garden", 4, null, false, default)).Name);
        Assert.Equal("Item", Assert.Single(catalog.Find("UNPLUGGED", 0, Next.Id, false, default)).Name);
        Assert.Empty(catalog.Find("", 3, 2, false, default));
        Assert.Throws<OperationCanceledException>(() => catalog.Find("garden", 4, null, false, new CancellationToken(true)));
    }

    [Fact]
    public async Task ExportIncludesOnlyMatchesWithFullUnicodeAndNeverReplacesAnExistingFile()
    {
        var folder = Directory.CreateTempSubdirectory("sf-review-");
        try
        {
            var matches = Source().Find("", 5, null, true, default);
            var first = await ReviewCatalog.ExportAsync(folder.FullName, matches, default);
            var next = await ReviewCatalog.ExportAsync(folder.FullName, matches, default);
            Assert.NotEqual(first, next);
            using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(first));
            var item = Assert.Single(doc.RootElement.GetProperty("items").EnumerateArray());
            Assert.Equal(Share, item.GetProperty("path").GetString());
            Assert.Equal(5, item.GetProperty("rating").GetInt32());
            Assert.Equal(Note, item.GetProperty("note").GetString());
            Assert.Equal(Green.Color, item.GetProperty("labels")[0].GetProperty("color").GetString());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReviewCatalog.ExportAsync(folder.FullName,
                matches, new CancellationToken(true)));
            Assert.Equal(2, folder.GetFiles().Length);
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void LabelsAreAvailableToRulesAndDoNotEscapeInFileEntryJson()
    {
        var entry = new FileEntry { Name = "Rose", Labels = [Green, Next] };
        var sample = FileVariables.From(entry, DateTimeOffset.UtcNow);
        Assert.True(FileExpression.Parse("hasLabel('APPROVED') && hasLabel('Next Up')").Matches(sample));
        Assert.False(FileExpression.Parse("hasLabel('Next')").Matches(sample));
        Assert.Equal("Approved, Next up", FileExpression.Parse("labels").Format(sample));
        Assert.Equal("Approved, Next up", EntryPresentation.ColumnText(entry, "labels"));
        Assert.DoesNotContain("Approved", JsonSerializer.Serialize(entry));
    }
}
