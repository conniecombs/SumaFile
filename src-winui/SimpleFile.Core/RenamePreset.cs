using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SimpleFile.Core;

/// <summary>Saves transformations only. Each use starts with a fresh selection and preview.</summary>
public sealed record RenamePreset(Guid Id, string Name, AdvancedRenamePlan Plan)
{
    public const string SettingKey = "rename.presets.v1";
    private const int MaxCount = 100;
    private const int MaxBytes = 512 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 8
    };

    [JsonIgnore] public bool BuiltIn => Id == Guid.Empty;
    public override string ToString() => Name;

    public static IReadOnlyList<RenamePreset> Examples =>
    [
        new(Guid.Empty, "Original names", AdvancedRenamePlan.CreateDefault()),
        new(Guid.Empty, "Photos by date", new()
        {
            TemplateEnabled = true, TemplatePattern = "{modified}_{n}", When = "!isFolder && (ext == 'jpg' || ext == 'jpeg' || ext == 'heic' || ext == 'png')",
            NumberMatchesOnly = true, OrderBy = "oldest", ExtensionEnabled = true
        }),
        new(Guid.Empty, "Number in each folder", new()
        {
            TemplateEnabled = true, TemplatePattern = "{parent} – {n}", OrderBy = "folder",
            NumberPerFolder = true, NumberMatchesOnly = true, When = "!isFolder"
        }),
        new(Guid.Empty, "Web filenames", new()
        {
            TemplateEnabled = true, TemplatePattern = "{=lower(trim(stem))}", ApplyPart = "base", When = "!isFolder",
            SeparatorEnabled = true, ExtensionEnabled = true, NumberConflicts = true
        }),
        new(Guid.Empty, "Swap last and first name", new()
        {
            ApplyPart = "base", ReplaceEnabled = true, ReplaceRegex = true,
            ReplaceFind = @"^([^,]+),\s*(.+)$", ReplaceWith = "$2 $1", When = "!isFolder"
        }),
        new(Guid.Empty, "Title case and spaces", new()
        {
            ApplyPart = "base", CapitalizeEnabled = true, CapitalizeMode = "words",
            SeparatorEnabled = true, SeparatorMode = "underscores-to-spaces"
        }),
    ];

    private RenamePreset Checked()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Name.Any(char.IsControl) ||
            Plan is null || Examples.Any(x => string.Equals(x.Name, Name.Trim(), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Choose a unique preset name of up to 80 characters.");
        var json = JsonSerializer.SerializeToElement(Plan);
        if (json.EnumerateObject().Any(p => p.Value.ValueKind == JsonValueKind.Null ||
            p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.Length > 4096))
            throw new InvalidDataException("The rename preset contains missing or oversized fields.");
        if (Plan.NumberPad is < 1 or > 10 || Plan.NumberStep < 1 || Plan.NumberStart < 0 || Plan.AddIndex < 0 ||
            Plan.OrderBy is not ("selection" or "name" or "descending" or "newest" or "oldest" or "smallest" or "largest" or "folder") ||
            Plan.ApplyPart is not ("full" or "base" or "extension") ||
            Plan.NumberPosition is not ("prefix" or "suffix" or "before-ext" or "replace") ||
            Plan.AddPosition is not ("prefix" or "suffix" or "before-ext" or "index") ||
            Plan.TrimMode is not ("both" or "start" or "end") ||
            Plan.ExtensionMode is not ("lower" or "upper" or "set" or "remove") ||
            Plan.CapitalizeMode is not ("first" or "words" or "title" or "sentence" or "upper" or "lower") ||
            Plan.SeparatorMode is not ("spaces-to-dashes" or "spaces-to-underscores" or "underscores-to-spaces" or "dashes-to-spaces" or "dots-to-spaces"))
            throw new InvalidDataException("Check the options and numbering in this rename preset.");
        if (Plan.TemplateEnabled) _ = new RenameTemplate(Plan.TemplatePattern);
        if (!string.IsNullOrWhiteSpace(Plan.When)) _ = FileExpression.Parse(Plan.When, requirePredicate: true);
        if (Plan.ReplaceEnabled && Plan.ReplaceRegex) CheckRegex(Plan.ReplaceFind);
        if (Plan.RemoveEnabled && Plan.RemoveRegex) CheckRegex(Plan.RemoveString);
        if (Plan.FilterEnabled && Plan.FilterRegex) CheckRegex(Plan.FilterText);
        return this with { Name = Name.Trim() };
    }

    private static void CheckRegex(string pattern)
    {
        try { _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException error) { throw new InvalidDataException(error.Message, error); }
    }

    public static IReadOnlyList<RenamePreset> Parse(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return [];
        CheckSize(source);
        var items = JsonSerializer.Deserialize<RenamePreset[]>(source, Options)
            ?? throw new InvalidDataException("The rename preset library is missing.");
        if (items.Length > MaxCount || items.Any(item => item is null))
            throw new InvalidDataException("Invalid rename preset library.");
        var checkedItems = items.Select(item => item.Checked()).ToArray();
        if (checkedItems.Select(item => item.Id).Distinct().Count() != items.Length ||
            checkedItems.Select(item => item.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            throw new InvalidDataException("The rename preset library contains duplicate names or identifiers.");
        return checkedItems.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public static async Task<IReadOnlyList<RenamePreset>> LoadAsync(ISettingsBackend backend, CancellationToken token = default) =>
        Parse(await backend.GetSettingAsync(SettingKey, token).ConfigureAwait(false));

    public static async Task SaveAsync(ISettingsBackend backend, RenamePreset preset,
        bool remove = false, CancellationToken token = default)
    {
        var validated = preset.Checked();
        using var lease = await SettingsWriteLease.AcquireAsync(SettingKey, token).ConfigureAwait(false);
        var items = (await LoadAsync(backend, token).ConfigureAwait(false)).Where(p => p.Id != preset.Id).ToList();
        if (!remove)
        {
            if (items.Count >= MaxCount) throw new InvalidDataException("You can save up to 100 rename presets.");
            if (items.Any(p => p.Name.Equals(validated.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("A rename preset with this name already exists.");
            items.Add(validated);
        }
        var json = JsonSerializer.Serialize(items, Options);
        CheckSize(json);
        await backend.SetSettingAsync(SettingKey, json, token).ConfigureAwait(false);
    }

    private static void CheckSize(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
            throw new InvalidDataException("The rename preset library is larger than 512 KiB.");
    }
}
