using System.Text.Json;
using SimpleFile.Core;
using Xunit;

namespace SimpleFile.Tests;

public sealed class FileExpressionTests
{
    private readonly FileVariables _sample = new(@"C:\Studio\A & b.JPG", "A & b.JPG", 6 * 1024 * 1024, false, false, false,
        "2026-03-04", "2024-04-02", new(2026, 3, 14, 18, 0, 0, TimeSpan.Zero), 12);

    [Theory]
    [InlineData("ext == 'jpg' && size > 5MiB", "true")]
    [InlineData("!isFolder && !isHidden && !isLink", "true")]
    [InlineData("size >= 6MB && size < 0.01GiB", "true")]
    [InlineData("4 + 5 * 3 - 2 % 2", "19")]
    [InlineData("(4 + 5) * -3", "-27")]
    [InlineData("2 + 2 == 4 || 2 > 1 && false", "true")]
    [InlineData("age == 10 && created < modified", "true")]
    [InlineData("round(size / 1MB, 2) + ' MB'", "6.29 MB")]
    [InlineData("if(age > 5, 'archive', 'recent')", "archive")]
    [InlineData("replace(lower(stem), ' & ', '-') + suffix", "a-b.JPG")]
    [InlineData("date(modified, 'yyyy-MM') + '/' + pad(index, 4)", "2026-03/0012")]
    [InlineData("glob(name, '*.JpG') && contains(name, '&') && ends(name, '.jpg')", "true")]
    [InlineData("folder + ' ' + upper(ext)", "Studio JPG")]
    [InlineData("slice('a🙂c',1,1) + length('a🙂c')", "🙂3")]
    [InlineData("title(trim('  TWO sTePs   '))", "Two Steps")]
    [InlineData("if(true, 'it''s fine', 'bad')", "it's fine")]
    [InlineData("false && 2 / 0 == 3", "false")]
    [InlineData("if(false, 1/0, 42)", "42")]
    public void ExpressionsAreDeterministicAndTyped(string source, string expected)
    {
        var expr = FileExpression.Parse(source);
        Assert.Equal(expected, expr.Format(_sample));
        Assert.Equal(expected, expr.Format(_sample));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("size > '3'")]
    [InlineData("size > ")]
    [InlineData("1.2.3")]
    [InlineData("1e500")]
    [InlineData("if(true, 1, 'different types')")]
    [InlineData("isfolder && 1")]
    [InlineData("exec('path')")]
    [InlineData("glob(ext)")]
    [InlineData("1 + ()")]
    [InlineData("5 5")]
    [InlineData("'unclosed")]
    [InlineData("name == 'a' ; other = 3")]
    [InlineData("name + name;")]
    [InlineData("name +")]
    [InlineData(" ")]
    public void RejectsMalformedAndUnsupportedCommands(string source) =>
        Assert.Throws<InvalidDataException>(() => FileExpression.Parse(source));

    [Fact]
    public void RejectsUnboundedWorkAndInvalidRuntimeValues()
    {
        Assert.Throws<InvalidDataException>(() => FileExpression.Parse(new string('!', 100) + "true"));
        Assert.Throws<InvalidDataException>(() => FileExpression.Parse(string.Join("+", Enumerable.Repeat("1", 175))));
        Assert.Throws<InvalidDataException>(() => FileExpression.Parse("ext", requirePredicate: true));
        Assert.Throws<InvalidDataException>(() => FileExpression.Parse("pad(index, 800)").Format(_sample));
        Assert.Throws<InvalidDataException>(() => FileExpression.Parse("1 / 0").Format(_sample));
        Assert.Throws<InvalidDataException>(() => FileExpression.Parse("date(modified, 'x')").Format(_sample));
        Assert.Throws<InvalidDataException>(() => FileExpression.Parse("replace(name,'x','1234567890')").Format(_sample with { Name = new string('x', 5000) }));
        Assert.Throws<InvalidDataException>(() => FileExpression.Parse("age > 2").Matches(_sample with { Modified = "" }));
    }
}

public sealed partial class WorkflowTests
{
    [Fact]
    public async Task StepConditionsUseProjectedNamesWithOriginalFacts()
    {
        var photo = Seed("Studio.JPG", "abc");
        var doc = Seed("note.txt", "first");
        File.SetLastWriteTime(photo, new DateTime(2025, 5, 2, 12, 0, 0));
        var workflow = Make(
            new(WorkflowAction.Rename, "{=lower(stem)}-{=date(modified,'yyyy')}.jpeg") { When = "ext == 'JPG' && size == 3" },
            new(WorkflowAction.Clipboard, "{index} {name} {sha256} {bytes}") { When = "ext == 'JPEG'" },
            new(WorkflowAction.Clipboard, "{=replace(stem, 'o', '}')}") { When = "ext == 'txt'" });
        var plan = WorkflowPlan.Build(workflow, Context(doc, photo));
        Assert.Equal(3, plan.Operations);
        Assert.True(File.Exists(photo));
        var clips = new List<string>();
        var ops = new FileOperationService(new ConfigurableIpc
        {
            BatchRenameHandler = (requests, _) => Task.FromResult(requests.Select(r =>
            {
                var path = Path.Combine(_root, r.NewName);
                File.Move(r.Path, path);
                return path;
            }).ToArray()),
        });
        await plan.RunAsync(ops, new(), false, (text, _) => { clips.Add(text); return Task.CompletedTask; });
        Assert.Equal(["002 studio-2025.jpeg ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad 3", "n}te"], clips);
        Assert.True(File.Exists(Path.Combine(_root, "studio-2025.jpeg")));
        Assert.True(File.Exists(doc));
    }

    [Fact]
    public void FilteredProgramUsesOnlyEligiblePathsAndUnmatchedStepDoesNotLaunch()
    {
        var first = Seed("one.txt");
        var two = Seed("two.jpg");
        var three = Seed("3.jpg");
        var program = Seed("viewer.exe");
        var plan = WorkflowPlan.Build(Make(
            new(WorkflowAction.RunProgram, program, "{paths}") { When = "ext == 'JPG'" },
            new(WorkflowAction.RunProgram, program, "{=upper(stem)}") { When = "ext == 'txt'" },
            new(WorkflowAction.RunProgram, program, "{paths}") { When = "size > 1GiB" }), Context(first, two, three));
        Assert.Equal(2, plan.Launches);
        Assert.Equal([two, three], plan.Steps[0].Lines[0].Arguments);
        Assert.Equal(["ONE"], plan.Steps[1].Lines[0].Arguments);
        Assert.Throws<InvalidDataException>(() => WorkflowPlan.Build(Make(
            new WorkflowStep(WorkflowAction.RunProgram, program, "{=upper(name)}")), Context(two, three)));
    }

    [Fact]
    public void UntrustedFilenamesCannotBecomeActiveFormulas()
    {
        var path = Seed("{=1+1}.txt");
        var plan = WorkflowPlan.Build(Make(new WorkflowStep(WorkflowAction.Clipboard, "{{name}} {=name} {name}")), Context(path));
        Assert.Equal("{name} {=1+1}.txt {=1+1}.txt", plan.Steps[0].Lines[0].Target);
        Assert.Throws<InvalidDataException>(() => WorkflowPlan.Build(Make(new WorkflowStep(WorkflowAction.Rename, "{='..'}")), Context(path)));
        Assert.Throws<InvalidDataException>(() => WorkflowPlan.Build(Make(new WorkflowStep(WorkflowAction.Clipboard, "{path}") { When = "name" }), Context(path)));
    }

    [Fact]
    public void ScriptRoundTripCreatesIndependentRecipeWithoutAuthorizations()
    {
        var original = Make(new WorkflowStep(WorkflowAction.Copy, @"{other}\{=upper(ext)}") { When = "size > 0" },
            new WorkflowStep(WorkflowAction.RunProgram, @"C:\Example\Viewer.exe", "{paths}"));
        var path = WorkflowScript.Export(_root, original, default);
        var script = WorkflowScript.Read(path, default);
        Assert.DoesNotContain(original.Id.ToString(), script);
        var restored = WorkflowScript.Parse(script);
        Assert.NotEqual(original.Id, restored.Id);
        Assert.Equal(original.Steps, restored.Steps);
        Assert.Equal(original.Name, restored.Name);
        Assert.Throws<InvalidDataException>(() => WorkflowScript.Parse(script.Replace("{", "{\"approved\":true,")));
        Assert.Throws<InvalidDataException>(() => WorkflowScript.Parse(script.Replace("\"name\":", "\"name\":\"other\",\"name\":")));
        Assert.Throws<InvalidDataException>(() => WorkflowScript.Parse(script.Replace("workflow.v1", "workflow.v100")));
        Assert.Throws<InvalidDataException>(() => WorkflowScript.Parse(script.Replace("size > 0", "size > missing")));
        Assert.Throws<InvalidDataException>(() => WorkflowScript.Parse(new string('a', WorkflowScript.MaximumBytes + 1)));
        Assert.Throws<OperationCanceledException>(() => WorkflowScript.Read(path, new(true)));
    }
}
