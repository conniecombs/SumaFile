using System.Runtime.InteropServices;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class MetadataEditTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sumafile-file-dates-");
    private static DateTime Today => new(2025, 10, 9, 15, 28, 43, DateTimeKind.Utc);
    private string Make(string name)
    {
        var path = Path.Combine(_root.FullName, name);
        File.WriteAllText(path, "same bytes");
        File.SetLastWriteTimeUtc(path, Today.AddDays(-3).AddTicks(40));
        return path;
    }

    public void Dispose()
    {
        foreach (var file in _root.EnumerateFiles()) file.IsReadOnly = false;
        _root.Delete(true);
    }

    private static MetadataChange[] Plan(MetadataEdit edit, params string[] paths) =>
        MetadataSource.ReadSelection(paths, default).Select(row => row.Project(edit, Today)).ToArray();

    [Fact]
    public async Task CanEditFileAndFolderAsOneStepAndRestoreTheExactValues()
    {
        var file = Make("Папка.txt");
        var folder = _root.CreateSubdirectory("Examples");
        var child = Path.Combine(folder.FullName, "unchanged.txt");
        File.Copy(file, child);
        var childBefore = FileRevision.ReadMetadata(child);
        var plan = Plan(new(new(DateAction.Other), new(DateAction.Now), Hidden: true, Archive: false), file, folder.FullName);
        var undo = new UndoStack();
        Assert.Equal(2, await undo.EditMetadataAsync(plan, default));
        Assert.Single(undo.History);
        foreach (var row in plan)
        {
            var actual = FileRevision.ReadMetadata(row.Source.Path);
            Assert.Equal(row.After, actual.Before);
            Assert.Equal(row.Source.Before.ModifiedUtc, actual.Before.CreatedUtc);
            Assert.Equal(Today, actual.Before.ModifiedUtc);
            Assert.Equal(FileAttributes.Hidden, actual.Before.Flags);
        }
        Assert.Equal(childBefore, FileRevision.ReadMetadata(child));
        await undo.UndoAsync();
        foreach (var row in plan) Assert.Equal(row.Source.Before, FileRevision.ReadMetadata(row.Source.Path).Before);
        await undo.RedoAsync();
        foreach (var row in plan) Assert.Equal(row.After, FileRevision.ReadMetadata(row.Source.Path).Before);
        Assert.Equal("same bytes", File.ReadAllText(file));
        await undo.UndoAsync();
    }

    [Fact]
    public async Task StackedEditsUndoAndRedoEvenWhenChangeTimeMoves()
    {
        var file = Make("a");
        var initial = FileRevision.ReadMetadata(file).Before;
        var undo = new UndoStack();
        await undo.EditMetadataAsync(Plan(new(ReadOnly: true, Archive: false), file), default);
        var readOnly = FileRevision.ReadMetadata(file).Before;
        Assert.Equal(FileAttributes.ReadOnly, readOnly.Flags);
        await undo.EditMetadataAsync(Plan(new(Modified: DateRule.Parse(DateAction.Shift, "-01:30"), ReadOnly: false), file), default);
        var shifted = FileRevision.ReadMetadata(file).Before;
        Assert.Equal(0, (int)shifted.Flags);
        Assert.Equal(initial.ModifiedUtc.AddMinutes(-90), shifted.ModifiedUtc);
        for (var i = 0; i < 2; i++)
        {
            await undo.UndoAsync();
            Assert.Equal(readOnly, FileRevision.ReadMetadata(file).Before);
            await undo.UndoAsync();
            Assert.Equal(initial, FileRevision.ReadMetadata(file).Before);
            await undo.RedoAsync();
            Assert.Equal(readOnly, FileRevision.ReadMetadata(file).Before);
            await undo.RedoAsync();
            Assert.Equal(shifted, FileRevision.ReadMetadata(file).Before);
        }
    }

    [Fact]
    public async Task StalePreviewStopsTheWholeJobBeforeTheFirstWrite()
    {
        var first = Make("a");
        var second = Make("b");
        var rows = Plan(new(ReadOnly: true), first, second);
        File.AppendAllText(second, "update");
        var undo = new UndoStack();
        await Assert.ThrowsAsync<IOException>(() => undo.EditMetadataAsync(rows, default));
        Assert.Equal(rows[0].Source.Revision, FileRevision.Read(first));
        Assert.False(undo.CanUndo);
    }

    [Fact]
    public async Task UndoDoesNotTouchAReplacementOrLoseItsReceipt()
    {
        var file = Make("a");
        var undo = new UndoStack();
        await undo.EditMetadataAsync(Plan(new(Modified: new(DateAction.Now)), file), default);
        File.Move(file, file + ".old");
        Make("a");
        File.SetLastWriteTimeUtc(file, Today);
        var replaced = FileRevision.ReadMetadata(file);
        await Assert.ThrowsAsync<IOException>(() => undo.UndoAsync());
        Assert.True(undo.CanUndo);
        Assert.Equal(replaced, FileRevision.ReadMetadata(file));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailureOrCancellationAfterTheFirstWriteRollsBack(bool cancel)
    {
        var first = Make("first");
        var second = Make("second");
        var undo = new UndoStack();
        var initial = FileRevision.ReadMetadata(first).Before;
        await undo.EditMetadataAsync(Plan(new(Archive: false), first), default);
        var rows = Plan(new(ReadOnly: true), first, second);
        using var stop = new CancellationTokenSource();
        var signal = new NotifyAfterFirstWrite(() =>
        {
            if (cancel) stop.Cancel();
            else File.AppendAllText(second, "late edit");
        });
        var run = undo.EditMetadataAsync(rows, stop.Token, signal);
        if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else await Assert.ThrowsAsync<IOException>(() => run);
        Assert.Equal(rows[0].Source.Before, FileRevision.ReadMetadata(first).Before);
        Assert.Equal(cancel ? "same bytes" : "same byteslate edit", File.ReadAllText(second));
        Assert.Single(undo.History);
        await undo.UndoAsync();
        Assert.Equal(initial, FileRevision.ReadMetadata(first).Before);
    }

    [Fact]
    public async Task InterruptedRollbackLeavesAnExternalEditAndReportsTheItem()
    {
        var first = Make("one");
        var second = Make("two");
        var rows = Plan(new(Archive: false), first, second);
        using var stop = new CancellationTokenSource();
        var error = await Assert.ThrowsAsync<IOException>(() => new UndoStack().EditMetadataAsync(rows, stop.Token,
            new NotifyAfterFirstWrite(() => { File.AppendAllText(first, "mine"); stop.Cancel(); })));
        Assert.Contains("Restoration failed", error.Message);
        Assert.Contains(first, error.Message);
        Assert.EndsWith("mine", File.ReadAllText(first));
    }

    private sealed class NotifyAfterFirstWrite(Action notify) : IProgress<string>
    {
        public void Report(string value)
        {
            if (value.StartsWith("Updated 1 ", StringComparison.Ordinal)) notify();
        }
    }

    [Fact]
    public async Task NothingSelectedOrNoChangesDoesNotAddHistory()
    {
        var file = Make("a");
        var undo = new UndoStack();
        Assert.Equal(0, await undo.EditMetadataAsync(Plan(new(), file), default));
        Assert.False(undo.CanUndo);
        Assert.Throws<IOException>(() => Plan(new(), file, file));
        Assert.Throws<IOException>(() => Plan(new(), file + ":other"));
        Assert.Throws<IOException>(() => Plan(new(), "relative.txt"));
        Assert.Throws<IOException>(() => Plan(new(), Path.GetPathRoot(file)!));
        Assert.Throws<OperationCanceledException>(() => MetadataSource.ReadSelection([file], new(true)));
    }

    [Fact]
    public void HardLinksAreExplicitlyRefused()
    {
        var file = Make("a");
        Assert.True(CreateHardLinkW(Path.Combine(_root.FullName, "b"), file, IntPtr.Zero));
        Assert.Contains("hard links", Assert.Throws<IOException>(() => Plan(new(), file)).Message);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CreateHardLinkW(string path, string existing, IntPtr security);

    [Theory]
    [InlineData("+02:00", 7200)]
    [InlineData("-00:01:10", -70)]
    [InlineData("0:15", 900)]
    [InlineData("12.02:00:00", 1044000)]
    [InlineData("-1.00:00:00", -86400)]
    public void ShiftsHaveAnExplicitUnambiguousUnit(string input, int seconds)
    {
        Assert.Equal(Today.AddSeconds(seconds), DateRule.Parse(DateAction.Shift, input).Apply(Today, Today, Today));
    }

    [Theory]
    [InlineData("3")]
    [InlineData("--01:00")]
    [InlineData("24:05:00")]
    [InlineData("01:80")]
    [InlineData("")]
    public void RejectsInvalidShifts(string input) =>
        Assert.Throws<FormatException>(() => DateRule.Parse(DateAction.Shift, input));

    [Fact]
    public void LocalDatesAreConsistentAcrossCulturesAndDst()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Central Standard Time");
        var rule = DateRule.Parse(DateAction.Set, "2025-10-09 10:28:43", zone);
        Assert.Equal(Today, rule.Apply(DateTime.MinValue, DateTime.MinValue, Today));
        Assert.Throws<FormatException>(() => DateRule.Parse(DateAction.Set, "2025-03-09 02:12", zone));
        Assert.Throws<FormatException>(() => DateRule.Parse(DateAction.Set, "2025-11-02 01:30", zone));
        Assert.Throws<FormatException>(() => DateRule.Parse(DateAction.Set, "10/09/25", zone));
        var old = DateRule.Parse(DateAction.Set, "1500-01-02", zone);
        Assert.Throws<FormatException>(() => old.Apply(Today, Today, Today));
    }
}
