using System.IO.Enumeration;

namespace SimpleFile.Core;

public sealed record WorkflowLine(string Source, string Target, IReadOnlyList<string>? Arguments = null)
{
    public string Details => Arguments == null ? Target : string.Join("  ", Arguments.Select(arg => $"“{arg}”"));
    public string Preview => Arguments != null
        ? string.Join(Environment.NewLine, new[] { Source }.Concat(Arguments.Select((arg, i) => $"  {i + 1}.   {arg}")))
        : string.IsNullOrEmpty(Source) ? Details : $"{Source}   →   {Details}";
}

public sealed record PlannedStep(WorkflowStep Step, IReadOnlyList<WorkflowLine> Lines)
{
    public string Label => $"{Step.Verb}  ·  {Lines.Count:N0}";
}

public sealed record WorkflowProgress(int Done, int Total, string Detail);

/// <summary>
/// An immutable preview resolves destinations, selection, time tokens and program arguments once.
/// Running uses the same paths, with a fresh revision check and create-only publication.
/// </summary>
public sealed partial class WorkflowPlan
{
    private const int MaxItems = 50_000;
    private const int MaxOperations = 250_000;
    private readonly Dictionary<string, string> _stamps = new(PathRules.PathComparer);
    private readonly Dictionary<string, string> _programs = new(PathRules.PathComparer);
    private readonly HashSet<string> _checkedFolders = new(PathRules.PathComparer);
    private readonly HashSet<string> _plannedFolders = new(PathRules.PathComparer);
    private readonly HashSet<string> _outputs = new(PathRules.PathComparer);
    private readonly List<PlannedStep> _steps = [];
    private int _started;

    public string Name { get; }
    public string Folder { get; }
    public int Count => _stamps.Count;
    public int Operations { get; private set; }
    public int Launches => _steps.Where(s => s.Step.Action == WorkflowAction.RunProgram).Sum(s => s.Lines.Count);
    public IReadOnlyList<PlannedStep> Steps => _steps;
    public IEnumerable<string> Affected => _outputs.Concat(_stamps.Keys).Concat(_plannedFolders).Append(Folder);

    private WorkflowPlan(string name, string folder)
    {
        Name = name;
        Folder = folder;
    }

    public static WorkflowPlan Build(Workflow definition, WorkflowContext context, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var recipe = definition.Checked();
        var folder = Location(context.Folder);
        var plan = new WorkflowPlan(recipe.Name, folder);
        var (current, inputFolders) = plan.ResolveInputs(recipe, context, token);
        var date = context.Now ?? DateTimeOffset.Now;
        var originals = current.ToArray();
        var facts = new Dictionary<int, FileVariables>();
        var digests = new Dictionary<int, string>();
        long characters = 0;

        // Metadata and content always refer to the original input. Name and
        // path refer to the output of the preceding rename or move, even if
        // that location won't exist until the reviewed workflow is executed.
        FileVariables Variables(int index, bool metadata)
        {
            var path = current[index];
            if (!metadata) return new(path, Path.GetFileName(path), 0, false, false, false, "", "", date, index + 1);
            if (!facts.TryGetValue(index, out var item))
            {
                var original = originals[index];
                var attrs = File.GetAttributes(original);
                var directory = attrs.HasFlag(FileAttributes.Directory);
                FileSystemInfo info = directory ? new DirectoryInfo(original) : new FileInfo(original);
                item = new(original, info.Name, info is FileInfo file ? file.Length : 0, directory,
                    attrs.HasFlag(FileAttributes.Hidden), false, info.LastWriteTimeUtc.ToString("O"),
                    info.CreationTimeUtc.ToString("O"), date, index + 1, context.Annotations?.Find(original),
                    context.FileTags?.GetValueOrDefault(original));
                FileRevision.Require(original, plan._stamps[original]);
                facts.Add(index, item);
            }
            return item with { Path = path, Name = Path.GetFileName(path) };
        }

        string Expand(WorkflowTemplate template, int index)
        {
            string? digest = null;
            if (template.NeedsDigest && !digests.TryGetValue(index, out digest))
            {
                var original = originals[index];
                using var file = FileRevision.OpenOrdinaryFile(original);
                digest = FileDigest.Read(file, token).ToLowerInvariant();
                FileRevision.Require(original, plan._stamps[original]);
                digests.Add(index, digest);
            }
            var text = template.Expand(folder, context.Other, Variables(index, template.NeedsMetadata), digest);
            characters += text.Length;
            if (characters > 32 * 1024 * 1024) throw new InvalidDataException("The preview is too large. Choose fewer items or shorter templates.");
            return text;
        }

        void Retarget(int index, string target)
        {
            var source = current[index];
            current[index] = target;
            if (inputFolders.Remove(source)) inputFolders.Add(target);
        }

        foreach (var step in recipe.Steps)
        {
            token.ThrowIfCancellationRequested();
            var condition = string.IsNullOrWhiteSpace(step.When) ? null : FileExpression.Parse(step.When, requirePredicate: true);
            bool Includes(int index)
            {
                token.ThrowIfCancellationRequested();
                return condition == null || condition.Matches(Variables(index, true));
            }
            if (step.Action == WorkflowAction.RunProgram)
            {
                var indices = Enumerable.Range(0, current.Count).Where(Includes).ToArray();
                if (indices.Length > 0) plan.Add(step, plan.ProgramLines(step, current, indices, Expand));
                continue;
            }

            var lines = new List<WorkflowLine>();
            var template = new WorkflowTemplate(step.Template);
            for (var i = 0; i < current.Count; i++)
            {
                if (!Includes(i)) continue;
                var source = current[i];
                var text = Expand(template, i);
                if (step.Action == WorkflowAction.Clipboard) { lines.Add(new("", text)); continue; }
                if (step.Action == WorkflowAction.Rename)
                {
                    if (!SyncPaths.ValidPart(text))
                        throw new InvalidDataException($"The new name is invalid. {text}");
                    var target = Path.Combine(Path.GetDirectoryName(source)!, text);
                    if (source == target) continue;
                    if (!PathRules.PathsEqual(target, source)) plan.Reserve(target);
                    lines.Add(new(source, target));
                    Retarget(i, target);
                    continue;
                }

                var destination = ResolveFolder(folder, text);
                if ((recipe.Input != WorkflowInput.CurrentFolder || step.Action != WorkflowAction.NewFolder) && UnderAny(destination, inputFolders))
                    throw new InvalidDataException($"The destination is inside a selected folder. {destination}");
                var missing = plan.InspectDirectory(destination, true);
                foreach (var parent in missing)
                {
                    if (step.Action == WorkflowAction.NewFolder) lines.Add(new("", parent));
                    else plan.AddDirectory(parent);
                }
                if (step.Action == WorkflowAction.NewFolder) continue;
                var output = Path.Combine(destination, Path.GetFileName(source));
                plan.Reserve(output);
                lines.Add(new(source, output));
                if (step.Action == WorkflowAction.Move) Retarget(i, output);
            }
            if (lines.Count != 0) plan.Add(step, lines.ToArray());
        }
        if (plan.Operations == 0) throw new InvalidDataException("Nothing would change.");
        return plan;
    }

    private (List<string> Paths, HashSet<string> Folders) ResolveInputs(Workflow recipe, WorkflowContext context, CancellationToken token)
    {
        InspectDirectory(Folder, false);
        var match = Masks(recipe.Pattern);
        if (recipe.Input != WorkflowInput.CurrentFolder && match.Length == 0)
            throw new InvalidDataException("Enter at least one file pattern.");
        var inputs = recipe.Input switch
        {
            WorkflowInput.Selection => context.Selected,
            WorkflowInput.CurrentFolder => [Folder],
            _ => Directory.EnumerateFiles(Folder, "*", new EnumerationOptions
            {
                IgnoreInaccessible = false,
                AttributesToSkip = FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReparsePoint,
            }),
        };
        var exclude = Masks(recipe.Exclude);
        var current = new List<string>();
        var inputFolders = new HashSet<string>(PathRules.PathComparer);
        foreach (var source in inputs)
        {
            token.ThrowIfCancellationRequested();
            var path = Location(source);
            var name = Path.GetFileName(path);
            if (recipe.Input != WorkflowInput.CurrentFolder && (!Matches(match, name) || Matches(exclude, name))) continue;
            if (current.Count >= MaxItems) throw new InvalidDataException($"Narrow the selection to {MaxItems:N0} items.");
            if ((recipe.Input != WorkflowInput.CurrentFolder || recipe.Steps.Any(s => s.Action == WorkflowAction.Copy))
                && PathRules.IsRootPath(path))
                throw new InvalidDataException("Select items inside a drive.");
            InspectDirectory(Path.GetDirectoryName(path) ?? Folder, false);
            var attrs = File.GetAttributes(path);
            if (attrs.HasFlag(FileAttributes.ReparsePoint)) throw new IOException($"Choose the original item instead of a link. {path}");
            if (attrs.HasFlag(FileAttributes.Directory)) inputFolders.Add(path);
            if (!_stamps.TryAdd(path, ReadStamp(path)))
                throw new InvalidDataException($"The selection contains duplicate or case-conflicting paths. {path}");
            current.Add(path);
        }
        if (current.Count == 0)
            throw new InvalidDataException(recipe.Input == WorkflowInput.Selection && context.Selected.Count == 0
                ? "Select files or folders, then preview this workflow." : "No files match these filters.");
        if (recipe.Input == WorkflowInput.FolderFiles) current.Sort(StringComparer.OrdinalIgnoreCase);
        if (inputFolders.Count > 0)
            foreach (var path in current)
                if (UnderAny(Path.GetDirectoryName(path), inputFolders))
                    throw new InvalidDataException("Select either a folder or its contents, not both.");
        return (current, inputFolders);
    }

    private WorkflowLine[] ProgramLines(WorkflowStep step, IReadOnlyList<string> current, int[] indices,
        Func<WorkflowTemplate, int, string> expand)
    {
        var program = Location(step.Template);
        if (program.StartsWith(@"\\", StringComparison.Ordinal) || new System.IO.DriveInfo(Path.GetPathRoot(program)!).DriveType == DriveType.Network)
            throw new InvalidDataException("Choose a local program.");
        InspectDirectory(Path.GetDirectoryName(program)!, false);
        if ((File.GetAttributes(program) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new InvalidDataException("Choose an executable file.");
        _programs[program] = ReadStamp(program);
        var arguments = WorkflowTemplate.Arguments(step.Arguments)
            .Select(arg => arg == "{paths}" ? null : new WorkflowTemplate(arg)).ToArray();
        if (!step.Each && indices.Length > 1 && arguments.Any(arg => arg?.NeedsItem == true))
            throw new InvalidDataException("For multiple items, use {paths} on its own line or turn on Run once per item.");
        var runs = step.Each ? indices.Length : 1;
        if (runs + Launches > 32) throw new InvalidDataException("This workflow would launch more than 32 processes.");
        var lines = new WorkflowLine[runs];
        for (var i = 0; i < runs; i++)
        {
            var args = new List<string>();
            long argumentLength = program.Length;
            void Argument(string value)
            {
                argumentLength += value.Length + 3L + value.Count(c => c == '"');
                if (argumentLength > 32_000) throw new InvalidDataException("The program arguments are too long. Select fewer items.");
                args.Add(value);
            }
            foreach (var line in arguments)
            {
                if (line is null)
                {
                    if (step.Each) Argument(current[indices[i]]);
                    else foreach (var n in indices) Argument(current[n]);
                }
                else Argument(expand(line, indices[i]));
            }
            lines[i] = new(program, "", args);
        }
        return lines;
    }

    private void AddDirectory(string path)
    {
        if (_steps.LastOrDefault() is { Step.Action: WorkflowAction.NewFolder, Lines: List<WorkflowLine> lines })
        {
            lines.Add(new("", path));
            if (++Operations > MaxOperations) throw new InvalidDataException("Use a smaller batch or fewer steps.");
        }
        else Add(new(WorkflowAction.NewFolder, ""), new List<WorkflowLine> { new("", path) });
    }

    private void Add(WorkflowStep step, IReadOnlyList<WorkflowLine> lines)
    {
        Operations += lines.Count;
        if (Operations > MaxOperations) throw new InvalidDataException("Use a smaller batch or fewer steps.");
        _steps.Add(new(step, lines));
    }

    private void Reserve(string target)
    {
        if (_plannedFolders.Contains(target) || !_outputs.Add(target) || NativePath.Existence(target) != PathExistence.Missing)
            throw new IOException($"Choose a new destination. This path already exists, is repeated or could not be checked. {target}");
    }

    private List<string> InspectDirectory(string path, bool allowCreate)
    {
        List<string> missing = [];
        var pending = new Stack<string>();
        for (string? p = path; p is not null && !_checkedFolders.Contains(p); p = Path.GetDirectoryName(p)) pending.Push(p);
        while (pending.TryPop(out var ancestor))
        {
            if (_outputs.Contains(ancestor)) throw new InvalidDataException($"A step already writes this path. {ancestor}");
            if (allowCreate && !PathRules.IsRootPath(ancestor) && NativePath.Existence(ancestor) == PathExistence.Missing)
            {
                _plannedFolders.Add(ancestor);
                missing.Add(ancestor);
            }
            else SyncPaths.RequireDirectory(ancestor);
            _checkedFolders.Add(ancestor);
        }
        return missing;
    }

    private static string ReadStamp(string path) => FileRevision.Read(path) is { Length: > 0 } stamp
        ? stamp : throw new IOException($"Could not identify this item. {path}");

    private static string[] Masks(string text) =>
        text.Split([';', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static bool Matches(string[] masks, string name) => masks.Any(mask => FileSystemName.MatchesSimpleExpression(mask, name, true));
    private static bool UnderAny(string? path, HashSet<string> folders)
    {
        for (var p = path; p is not null; p = Path.GetDirectoryName(p))
            if (folders.Contains(p)) return true;
        return false;
    }

    private static string ResolveFolder(string folder, string template)
    {
        if (string.IsNullOrWhiteSpace(template) || template.Split(['\\', '/']).Any(part => part is "." or "..")
            || Path.IsPathRooted(template) && !Path.IsPathFullyQualified(template))
            throw new InvalidDataException("Enter a full folder path or a subfolder without parent references.");
        return Location(Path.IsPathFullyQualified(template) ? template : Path.Combine(folder, template));
    }

    private static string Location(string path)
    {
        if (!Path.IsPathFullyQualified(path) || PathRules.IsRecycleBinPath(path)
            || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("Choose a regular folder on a drive or share.");
        var result = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        foreach (var part in result[Path.GetPathRoot(result)!.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
            if (!SyncPaths.ValidPart(part)) throw new InvalidDataException($"Check the path. {path}");
        return result;
    }
}
