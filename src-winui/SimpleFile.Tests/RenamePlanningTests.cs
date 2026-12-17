using System.Text.Json;
using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public class RenamePlanningTests
{
    private static AdvancedRenameTarget Target(string name, int index = 0, string parent = @"C:\photos",
        bool folder = false, ulong bytes = 0, string modified = "") => new()
    {
        Entry = new() { Path = Path.Combine(parent, name), Name = name, IsDir = folder, Size = bytes, Modified = modified },
        Index = index, ParentPath = parent
    };

    private static AdvancedRenamePlan Template(string pattern) => new() { TemplateEnabled = true, TemplatePattern = pattern };

    [Fact]
    public void TemplateTreatsFilenamesAsDataAndBracesAsLiteral()
    {
        var row = Target("{n}{time}{date}{ext}.txt");
        var plan = Template("{base}-{{n}}-{=upper(ext)}-{n}");
        Assert.Equal("{n}{time}{date}{ext}-{n}-TXT-001.txt", AdvancedRename.BuildName(row.Entry, 0, plan));
        Assert.Equal("folder.2025-001", AdvancedRename.BuildName(Target("folder.2025", folder: true).Entry, 0, Template("{base}-{n}")));
        Assert.Equal("{ok}.txt", AdvancedRename.BuildName(row.Entry, 0, Template("{=if(isFolder,'x','{ok}')}")));
    }

    [Fact]
    public void FilteredRunsCanRestartInEachFolderAndUseNaturalOrdering()
    {
        var plan = Template("{parent}_{n}_{=upper(stem)}");
        plan.When = "!isFolder && size >= 1KiB";
        plan.OrderBy = "folder";
        plan.NumberMatchesOnly = true;
        plan.NumberPerFolder = true;
        var review = AdvancedRename.BuildPreview([
            Target("slide10.jpg", 0, bytes: 1100), Target("slide1.jpg", 1, bytes: 1000),
            Target("slide2.jpg", 2, bytes: 1100), Target("slide4.jpg", 3, @"C:\work", bytes: 2300)
        ], plan);
        Assert.Equal(["photos_001_SLIDE2.jpg", "photos_002_SLIDE10.jpg", "work_001_SLIDE4.jpg"], review.AllRows.Select(x => x.NewName));
    }

    [Fact]
    public void FileDatesAndSizeAreDifferentFromTheTimeOfTheRename()
    {
        var source = Target("day.jpg", bytes: 101, modified: "2024-07-09T12:00:00");
        var plan = Template("{modified} {=date(modified,'MMM')} {bytes} {yyyy} {n}");
        plan.NumberStart = int.MaxValue;
        plan.NumberStep = 3;
        var renamed = AdvancedRename.BuildName(source.Entry, 1, plan, new DateTimeOffset(2026, 1, 1, 4, 0, 0, TimeSpan.Zero));
        Assert.Equal("2024-07-09 Jul 101 2026 2147483650.jpg", renamed);
        Assert.Equal("error", AdvancedRename.BuildPreview([Target("no-date.txt")], plan).Mode);
    }

    [Theory]
    [InlineData("{no}","")]
    [InlineData("{=1 / 0}","")]
    [InlineData("{=upper(stem)","")]
    [InlineData("{n}","ext")]
    [InlineData("{n}","isFolder == 5")]
    public void InvalidFormulasHaveNoActionablePreview(string pattern, string condition)
    {
        var plan = Template(pattern);
        plan.When = condition;
        var result = AdvancedRename.BuildPreview([Target("a.txt")], plan);
        Assert.Equal("error", result.Mode);
        Assert.Empty(result.AllRows);
        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public void NumberingLeavesOriginalNamesAvailableAndReservesLaterNaturalTargets()
    {
        var plan = Template("{=if(stem == 'c', 'Photo (1)', 'Photo')}");
        plan.NumberConflicts = true;
        var result = AdvancedRename.BuildPreview([Target("a.jpg"), Target("Photo.jpg"), Target("b.jpg"), Target("c.jpg")], plan);
        Assert.Equal(["Photo (2).jpg", "Photo.jpg", "Photo (3).jpg", "Photo (1).jpg"], result.AllRows.Select(x => x.NewName));
        Assert.Equal(0, result.InvalidCount);
        Assert.Equal(2, result.AllRows.Count(x => x.ConflictNumbered));
    }

    [Fact]
    public void FileSystemReviewRejectsExistingSiblingAllowsSwapsAndDetectsReplacement()
    {
        var folder = Directory.CreateTempSubdirectory("sf-rename-plan-");
        try
        {
            var a = Target("a.txt", 0, folder.FullName);
            var b = Target("b.txt", 1, folder.FullName);
            File.WriteAllText(a.Entry.Path, "one");
            File.WriteAllText(b.Entry.Path, "two");
            File.WriteAllText(Path.Combine(folder.FullName, "b (1).txt"), "extra");
            var plan = Template("b");
            var blocked = AdvancedRename.BuildPreview([a], plan, checkFileSystem: true);
            Assert.Equal(1, blocked.InvalidCount);
            plan.NumberConflicts = true;
            var numbered = AdvancedRename.BuildPreview([a], plan, checkFileSystem: true);
            Assert.Equal("b (2).txt", Assert.Single(numbered.AllRows).NewName);
            var swap = AdvancedRename.BuildPreview([a, b], Template("{=if(stem == 'a','b','a')}"), checkFileSystem: true);
            Assert.Equal(0, swap.InvalidCount);
            Assert.Equal(2, swap.ChangedCount);
            AdvancedRename.VerifyReviewed(swap.AllRows);
            var time = File.GetLastWriteTimeUtc(a.Entry.Path);
            File.Move(a.Entry.Path, a.Entry.Path + ".save");
            File.WriteAllText(a.Entry.Path, "new");
            File.SetLastWriteTimeUtc(a.Entry.Path, time);
            Assert.Throws<IOException>(() => AdvancedRename.VerifyReviewed(swap.AllRows));
            Assert.Equal("two", File.ReadAllText(b.Entry.Path));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task HiddenWindowsEntriesAndDotfilesRespectScope()
    {
        var hidden = Target("hidden.txt").Entry;
        hidden.IsHidden = true;
        var selected = new[] { hidden, Target(".notes").Entry, Target("report.txt").Entry };
        var limited = await AdvancedRename.CollectTargetsAsync(selected, "", new(), (_, _) => throw new Exception());
        Assert.Equal("report.txt", Assert.Single(limited).Entry.Name);
        var all = await AdvancedRename.CollectTargetsAsync(selected, "", new() { ScopeHidden = true }, (_, _) => throw new Exception());
        Assert.Equal(3, all.Count);
    }

    [Fact]
    public async Task StoredPresetsAreSelectionFreeValidatedAndSavedUnderOneLease()
    {
        var backend = new Store();
        var plans = Enumerable.Range(1, 8).Select(i => new RenamePreset(Guid.NewGuid(), $"Project {i}", Template("{=lower(stem)}_{n}"))).ToArray();
        await Task.WhenAll(plans.Select(p => RenamePreset.SaveAsync(backend, p)));
        Assert.Equal(8, (await RenamePreset.LoadAsync(backend)).Count);
        Assert.DoesNotContain("ParentPath", backend.Text);
        var duplicate = plans[0] with { Id = Guid.NewGuid(), Name = " PROJECT 1 " };
        await Assert.ThrowsAsync<InvalidDataException>(() => RenamePreset.SaveAsync(backend, duplicate));
        await RenamePreset.SaveAsync(backend, plans[0] with { Name = "New name" });
        await RenamePreset.SaveAsync(backend, plans[1], remove: true);
        var saved = await RenamePreset.LoadAsync(backend);
        Assert.Equal(7, saved.Count);
        Assert.Equal("New name", saved.Single(x => x.Id == plans[0].Id).Name);
        foreach (var sample in RenamePreset.Examples)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => RenamePreset.SaveAsync(backend, sample));
            Assert.NotEqual("error", AdvancedRename.BuildPreview([Target("Sky.JPG", modified: "2025-02-05")], sample.Plan).Mode);
        }
    }

    [Fact]
    public async Task DamagedOrInvalidPresetsCannotDisplaceAnExistingLibrary()
    {
        var backend = new Store { Text = "{broken" };
        var next = new RenamePreset(Guid.NewGuid(), "Test", Template("x"));
        await Assert.ThrowsAsync<JsonException>(() => RenamePreset.SaveAsync(backend, next));
        Assert.Equal("{broken", backend.Text);
        next.Plan.NumberPad = 100000;
        Assert.Throws<InvalidDataException>(() => RenamePreset.Parse(JsonSerializer.Serialize(new[] { next })));
        next.Plan.NumberPad = 3;
        next.Plan.When = "upper(name)";
        Assert.Throws<InvalidDataException>(() => RenamePreset.Parse(JsonSerializer.Serialize(new[] { next })));
    }

    private sealed class Store : ISettingsBackend
    {
        public string? Text;
        public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
        {
            var initial = Text;
            await Task.Yield();
            return initial;
        }

        public Task<IReadOnlyDictionary<string, string?>> GetSettingsAsync(IReadOnlyList<string> keys, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task SetSettingAsync(string key, string value, CancellationToken ct = default)
        {
            Text = value;
            return Task.CompletedTask;
        }
    }
}
