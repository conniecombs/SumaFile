using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

[JsonConverter(typeof(JsonStringEnumConverter<WorkflowInput>))]
public enum WorkflowInput { Selection, FolderFiles, CurrentFolder }

[JsonConverter(typeof(JsonStringEnumConverter<WorkflowAction>))]
public enum WorkflowAction { Copy, Move, Rename, NewFolder, RunProgram, Clipboard }

public sealed record WorkflowStep(WorkflowAction Action, string Template, string Arguments = "", bool Wait = false, bool Each = false)
{
    public string When { get; init; } = "";
    [JsonIgnore]
    public string Verb => Action switch
    {
        WorkflowAction.Copy => "Copy to folder",
        WorkflowAction.Move => "Move to folder",
        WorkflowAction.Rename => "Rename",
        WorkflowAction.NewFolder => "Create folder",
        WorkflowAction.RunProgram => "Run program",
        WorkflowAction.Clipboard => "Copy text to clipboard",
        _ => throw new InvalidDataException("Unknown workflow step."),
    };

    [JsonIgnore] public string Label => $"{Verb}  ·  {Template}" + (string.IsNullOrWhiteSpace(When) ? "" : $"  ·  if {When}");
}

/// <summary>Saved instructions never run when loaded, imported or selected. A fresh plan is reviewed on every run.</summary>
public sealed partial record Workflow
{
    public const string SettingKey = "automation.workflows.v1";
    public const string CommandPrefix = "workflow:";
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "";
    public WorkflowInput Input { get; init; }
    public string Pattern { get; init; } = "*";
    public string Exclude { get; init; } = "";
    public WorkflowStep[] Steps { get; init; } = [];
    [JsonIgnore] public string CommandId => CommandPrefix + Id.ToString("N");

    public Workflow Checked()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Name.Any(char.IsControl))
            throw new InvalidDataException("Give the workflow a name of up to 80 characters.");
        if (!Enum.IsDefined(Input) || Pattern is null || Exclude is null || Pattern.Length + Exclude.Length > 2048)
            throw new InvalidDataException("Check the file filters.");
        if (Steps is not { Length: >= 1 and <= 24 })
            throw new InvalidDataException("Add between 1 and 24 steps.");
        foreach (var step in Steps)
        {
            if (step is null || !Enum.IsDefined(step.Action) || string.IsNullOrWhiteSpace(step.Template)
                || step.Arguments is null || step.Template.Length > 32767 || step.Arguments.Length > 32767)
                throw new InvalidDataException("Complete every workflow step.");
            if (step.Template.Contains('\0') || step.Arguments.Contains('\0')) throw new InvalidDataException("A command cannot contain a null character.");
            if (step.When is null || step.When.Length > 2048) throw new InvalidDataException("Check the step condition.");
            if (!string.IsNullOrWhiteSpace(step.When)) FileExpression.Parse(step.When, requirePredicate: true);
            if (Input == WorkflowInput.CurrentFolder && step.Action is WorkflowAction.Move or WorkflowAction.Rename)
                throw new InvalidDataException("Select a folder in its parent to rename or move it.");
            if (step.Action == WorkflowAction.RunProgram)
            {
                if (!Path.IsPathFullyQualified(step.Template) || !Path.GetExtension(step.Template).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Choose an executable by its full path.");
                foreach (var line in WorkflowTemplate.Arguments(step.Arguments))
                    if (line != "{paths}") WorkflowTemplate.Validate(line);
            }
            else WorkflowTemplate.Validate(step.Template);
        }
        return CheckBindings() with { Name = Name.Trim(), Pattern = string.IsNullOrWhiteSpace(Pattern) ? "*" : Pattern.Trim(),
            Exclude = Exclude.Trim(), Steps = [.. Steps] };
    }

    public static async Task<IReadOnlyList<Workflow>> LoadAsync(ISettingsBackend backend, CancellationToken token = default)
    {
        var value = await backend.GetSettingAsync(SettingKey, token).ConfigureAwait(false);
        return Parse(value);
    }

    internal static IReadOnlyList<Workflow> Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        if (System.Text.Encoding.UTF8.GetByteCount(value) > 512 * 1024)
            throw new InvalidDataException("The workflow library is too large to load.");
        var entries = JsonSerializer.Deserialize<Workflow[]>(value) ?? [];
        if (entries.Length > 200 || entries.Any(w => w == null) || entries.Select(w => w.Id).Distinct().Count() != entries.Length)
            throw new InvalidDataException("Check saved workflow names and identifiers.");
        return entries.Select(w => w.Checked()).OrderBy(w => w.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static async Task SaveAsync(ISettingsBackend backend, Workflow definition, bool remove = false, CancellationToken token = default)
    {
        using var lease = await SettingsWriteLease.AcquireAsync(SettingKey, token).ConfigureAwait(false);
        var updated = (await LoadAsync(backend, token).ConfigureAwait(false)).Where(item => item.Id != definition.Id).ToList();
        if (!remove)
        {
            var normalized = definition.Checked();
            if (updated.Count >= 200) throw new InvalidDataException("You can save up to 200 workflows.");
            if (updated.Any(item => item.Name.Equals(normalized.Name, StringComparison.CurrentCultureIgnoreCase)))
                throw new InvalidDataException("A workflow with that name already exists.");
            if (normalized.Shortcut.Length > 0 && normalized.ShortcutConflict(ShortcutEntries(updated)) != null)
                throw new InvalidDataException("That shortcut is assigned to another workflow.");
            updated.Add(normalized);
        }
        var json = JsonSerializer.Serialize(updated);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 512 * 1024)
            throw new InvalidDataException("The workflow library is too large to save.");
        await backend.SetSettingAsync(SettingKey, json, token).ConfigureAwait(false);
    }
}
