using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

public sealed record FolderFilterPreset(Guid Id, string Name, string Query)
{
    internal const string CommandPrefix = "folder-filter:";
    internal string CommandId => CommandPrefix + Id.ToString("N");
    internal AppCommand Command => new(CommandId, $"Filter · {Name}", "Folder filters");

    internal void Check()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Name != Name.Trim()
            || Name.Any(ch => char.IsControl(ch) || char.GetUnicodeCategory(ch) == UnicodeCategory.Format))
            throw new InvalidDataException("Choose a filter name of 1 to 80 characters.");
        if (string.IsNullOrWhiteSpace(Query) || Query.Length > 2048 || Query.Any(char.IsControl))
            throw new InvalidDataException("Enter a single line of up to 2,048 characters.");
        if (new FolderFilter(Query).Error is { } problem) throw new InvalidDataException(problem);
    }
}

/// <summary>Each open editor owns a snapshot. One compared write saves its changes, including renames and removals.</summary>
internal sealed class FolderFilterPresets
{
    internal const string SettingKey = "folder.filters.v1";
    private const int Maximum = 100;
    private const int ByteLimit = 512 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 4,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        IgnoreReadOnlyProperties = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
    private readonly string? _original;
    private readonly FolderFilterPreset[] _saved;
    internal FolderFilterPreset[] Items { get; private set; }
    internal bool Changed => !_saved.SequenceEqual(Items);

    internal FolderFilterPresets(string? json)
    {
        _original = json;
        _saved = Items = Parse(json);
    }

    internal static FolderFilterPreset[] Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        if (Encoding.UTF8.GetByteCount(json) > ByteLimit) throw new InvalidDataException("Saved filters exceed 512 KiB.");
        try
        {
            var filters = JsonSerializer.Deserialize<FolderFilterPreset[]>(json, Options)
                ?? throw new InvalidDataException("Choose a file with a list of folder filters.");
            return Validate(filters);
        }
        catch (JsonException error) { throw new InvalidDataException("Cannot read the saved folder filters.", error); }
    }

    private static FolderFilterPreset[] Validate(FolderFilterPreset[] items)
    {
        if (items.Length > Maximum || items.Any(item => item is null))
            throw new InvalidDataException($"Keep up to {Maximum} saved folder filters.");
        foreach (var item in items) item.Check();
        if (items.DistinctBy(i => i.Id).Count() != items.Length ||
            items.DistinctBy(i => i.Name, StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            throw new InvalidDataException("That name is already in use. Choose another name or update the existing filter.");
        return items.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal void Put(FolderFilterPreset item) =>
        Items = Validate([.. Items.Where(i => i.Id != item.Id), item]);

    internal void Remove(Guid id) => Items = Items.Where(item => item.Id != id).ToArray();

    internal static async Task<FolderFilterPresets> ReadAsync(ISettingsBackend backend, CancellationToken ct = default)
    {
        var json = await backend.GetSettingAsync(SettingKey, ct).ConfigureAwait(false);
        return new FolderFilterPresets(json);
    }

    internal async Task CommitAsync(IAtomicSettingsBackend backend, CancellationToken ct = default)
    {
        if (!Changed) return;
        var json = JsonSerializer.Serialize(Items, Options);
        if (Encoding.UTF8.GetByteCount(json) > ByteLimit) throw new InvalidDataException("Saved filters exceed 512 KiB.");
        var before = new Dictionary<string, string?> { [SettingKey] = _original };
        var update = new Dictionary<string, string?> { [SettingKey] = json };
        if (!await backend.TryUpdateSettingsAsync(before, update, ct).ConfigureAwait(false))
            throw new IOException("Filters changed in another window. Reopen the filter library to see the latest version.");
    }
}
