using SimpleFile.Core;
using SimpleFile.Ipc;
using Xunit;

namespace SimpleFile.Tests;

public sealed partial class WorkflowTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sumafile-workflows-").FullName;
    private readonly DateTimeOffset _date = new(2026, 6, 5, 8, 30, 0, TimeSpan.Zero);
    public void Dispose() => Directory.Delete(_root, true);
    private string Seed(string name, string text = "sample")
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, text);
        return path;
    }

    private WorkflowContext Context(params string[] files) => new(_root, null, files, _date);
    private static Workflow Make(params WorkflowStep[] steps) => new() { Name = "Studio", Steps = steps };

    [Fact]
    public async Task SelectionAndFiltersMakeAnExactDryRunAndLeaveUnselectedFilesAlone()
    {
        var first = Seed("Café.JPG");
        var second = Seed("Coast.png");
        Seed("Draft.png");
        Seed("Meetings.pdf");
        var recipe = Make(new(WorkflowAction.Copy, @"{folder}\Sorted\{ext}"),
            new(WorkflowAction.Rename, "{date}-{index}-{stem}{suffix}"),
            new(WorkflowAction.Clipboard, "{name}")) with
        {
            Input = WorkflowInput.FolderFiles, Pattern = "*.jpg; *.png", Exclude = "Draft*",
        };
        var plan = WorkflowPlan.Build(recipe, Context());
        Assert.False(Directory.Exists(Path.Combine(_root, "Sorted")));
        Assert.Equal(2, plan.Count);
        Assert.Equal(4, plan.Steps.Count);
        var undo = new UndoStack();
        var service = new FileOperationService(new ConfigurableIpc
        {
            CreateDirectoryHandler = (parent, name, _) => Task.FromResult(Directory.CreateDirectory(Path.Combine(parent, name)).FullName),
            CopyItemsWithProgressHandler = (items, _, _, _) => Task.FromResult(items.Select(item =>
            {
                Assert.Equal("create-only", item.Action);
                File.Copy(item.Source, item.Destination);
                return new TransferResult { Source = item.Source, Destination = item.Destination };
            }).ToArray()),
            BatchRenameHandler = (entries, _) => Task.FromResult(entries.Select(entry =>
            {
                var target = Path.Combine(_root, entry.NewName);
                File.Move(entry.Path, target);
                return target;
            }).ToArray()),
        });
        var clipboard = "";
        await plan.RunAsync(service, undo, false, (text, _) => { clipboard = text; return Task.CompletedTask; });
        Assert.Equal("2026-06-05-001-Café.JPG" + Environment.NewLine + "2026-06-05-002-Coast.png", clipboard);
        Assert.False(File.Exists(first));
        Assert.False(File.Exists(second));
        Assert.Equal("sample", File.ReadAllText(Path.Combine(_root, "Sorted", "jpg", "Café.JPG")));
        Assert.True(File.Exists(Path.Combine(_root, "Draft.png")));
        Assert.True(File.Exists(Path.Combine(_root, "Meetings.pdf")));
        Assert.Equal("Rename 2 items", undo.NextUndoDescription);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.RunAsync(service, undo, false, (_, _) => Task.CompletedTask));
    }

    [Fact]
    public async Task ProgramAndVariableValuesStaySeparateAndRequireExplicitApprovalEveryTime()
    {
        var first = Seed("A & {folder}.jpg");
        var second = Seed("-B 2.jpg");
        var program = Seed("sample.exe");
        var recipe = Make(new WorkflowStep(WorkflowAction.RunProgram, program, "--name=Review notes\n{paths}\n{{folder}}"));
        var plan = WorkflowPlan.Build(recipe, Context(first, second));
        var invocation = Assert.Single(Assert.Single(plan.Steps).Lines);
        var info = plan.ProgramStart(invocation);
        Assert.False(info.UseShellExecute);
        Assert.Equal(program, info.FileName);
        Assert.Equal(["--name=Review notes", first, second, "{folder}"], info.ArgumentList);
        Assert.Empty(info.Arguments);
        await Assert.ThrowsAsync<InvalidOperationException>(() => plan.RunAsync(
            new(new ConfigurableIpc()), new(), false, (_, _) => Task.CompletedTask));
        File.AppendAllText(program, "different program");
        await Assert.ThrowsAsync<IOException>(() => plan.RunAsync(new(new ConfigurableIpc()), new(), true, (_, _) => Task.CompletedTask));
    }

    [Fact]
    public void ProgramSupportsEachItemAndRejectsAmbiguousPlaceholders()
    {
        var program = Seed("app.exe");
        var context = Context(Seed("a {date}.png"), Seed("b.jpeg"));
        var single = new WorkflowStep(WorkflowAction.RunProgram, program, "{name}\n{path}");
        Assert.Throws<InvalidDataException>(() => WorkflowPlan.Build(Make(single), context));
        var plan = WorkflowPlan.Build(Make(single with { Each = true }), context);
        Assert.Equal(2, plan.Launches);
        Assert.Equal("a {date}.png", plan.Steps[0].Lines[0].Arguments![0]);
        Assert.Throws<InvalidDataException>(() => WorkflowPlan.Build(Make(single with { Arguments = "file={paths}" }), context));
    }

    [Fact]
    public async Task CancellationAfterCreatingAParentKeepsItsUndoAndStopsBeforeTheChild()
    {
        var source = Seed("report.txt");
        var recipe = Make(new WorkflowStep(WorkflowAction.NewFolder, @"Drafts\Incoming"));
        var plan = WorkflowPlan.Build(recipe, Context(source));
        Assert.Equal(2, plan.Operations);
        using var stop = new CancellationTokenSource();
        var undo = new UndoStack();
        var service = new FileOperationService(new ConfigurableIpc
        {
            CreateDirectoryHandler = (parent, name, _) =>
            {
                var created = Directory.CreateDirectory(Path.Combine(parent, name));
                stop.Cancel();
                return Task.FromResult(created.FullName);
            },
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            plan.RunAsync(service, undo, false, (_, _) => Task.CompletedTask, token: stop.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(Path.Combine(_root, "Drafts")));
        Assert.Equal("Create folder", undo.NextUndoDescription);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            plan.RunAsync(service, undo, false, (_, _) => Task.CompletedTask));
    }

    [Fact]
    public async Task ChangedSourceAndCancelledWorkDoNotStartTheFirstStep()
    {
        var source = Seed("report.txt");
        var recipe = Make(new WorkflowStep(WorkflowAction.NewFolder, "Notes"));
        var plan = WorkflowPlan.Build(recipe, Context(source));
        File.AppendAllText(source, "edited");
        await Assert.ThrowsAsync<IOException>(() => plan.RunAsync(new(new ConfigurableIpc()), new(), false, (_, _) => Task.CompletedTask));
        Assert.ThrowsAny<OperationCanceledException>(() => WorkflowPlan.Build(recipe, Context(source), new(true)));
        Assert.False(Directory.Exists(Path.Combine(_root, "Notes")));
    }

    [Theory]
    [InlineData(WorkflowAction.Move, "{folder}")]
    [InlineData(WorkflowAction.Move, "{other}")]
    [InlineData(WorkflowAction.Copy, "../Unsafe")]
    [InlineData(WorkflowAction.Rename, "COM1.txt")]
    [InlineData(WorkflowAction.Rename, "existing.txt")]
    [InlineData(WorkflowAction.Rename, "duplicate")]
    [InlineData(WorkflowAction.Rename, "{unknown}")]
    [InlineData(WorkflowAction.RunProgram, "relative.exe")]
    [InlineData(WorkflowAction.RunProgram, "run.cmd")]
    public void UnsafeOrOverlappingOutputIsRejectedBeforeAnyMutation(WorkflowAction action, string template)
    {
        Seed("existing.txt");
        var context = Context(Seed("one"), Seed("two"));
        Assert.ThrowsAny<Exception>(() => WorkflowPlan.Build(Make(new WorkflowStep(action, template)), context));
        Assert.Equal(3, Directory.GetFiles(_root).Length);
    }

    [Fact]
    public void AFolderCannotCopyIntoItselfOrOverlapAnotherInput()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "Child")).FullName;
        var recipe = Make(new WorkflowStep(WorkflowAction.Copy, "Child"));
        Assert.Throws<InvalidDataException>(() => WorkflowPlan.Build(recipe with { Input = WorkflowInput.CurrentFolder }, Context()));
        Assert.Throws<InvalidDataException>(() => WorkflowPlan.Build(recipe, Context(nested, Seed(@"Child\sample"))));
    }

    [Fact]
    public async Task StorePreservesOtherRecipesAndRejectsDuplicateNames()
    {
        var service = new FileOperationService(new ConfigurableIpc());
        var first = Make(new WorkflowStep(WorkflowAction.Clipboard, "{path}"));
        var second = first with { Id = Guid.NewGuid(), Name = "Other" };
        await Task.WhenAll(Workflow.SaveAsync(service, first), Workflow.SaveAsync(service, second));
        Assert.Equal(2, (await Workflow.LoadAsync(service)).Count);
        await Assert.ThrowsAsync<InvalidDataException>(() => Workflow.SaveAsync(service, first with { Name = "OTHER" }));
        await Workflow.SaveAsync(service, first, true);
        Assert.Equal(second.Id, Assert.Single(await Workflow.LoadAsync(service)).Id);
    }
}
