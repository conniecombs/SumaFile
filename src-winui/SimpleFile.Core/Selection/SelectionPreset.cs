using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

/// <summary>Save the question, never the list of paths that matched it on one visit.</summary>
internal sealed record SelectionPreset(Guid Id, string Name, SelectionRule Rule)
{
    internal const string CommandPrefix = "selection-preset:";
    internal string CommandId => CommandPrefix + Id.ToString("N");
    internal AppCommand Command => new(CommandId, $"Select · {Name}", "Selection rules");

    internal void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Name != Name.Trim()
            || Name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
            throw new InvalidDataException("Give the rule a name of 1 to 80 characters.");
        if (Rule is not { Include.Length: <= 1024, Exclude.Length: <= 1024, When.Length: <= 2048 }
            || Rule.Include.Any(char.IsControl) || Rule.Exclude.Any(char.IsControl) || Rule.When.Any(char.IsControl))
            throw new InvalidDataException("Use one line for each mask and condition.");
        _ = Rule.Compile();
    }
}

internal sealed class SelectionPresets(ISettingsBackend backend)
{
    internal const string SettingKey = "selection.presets.v1";
    internal const int Maximum = 100;
    private const int MaximumBytes = 512 * 1024;
    private static readonly JsonSerializerOptions Options = new()
    {
        MaxDepth = 5,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static SelectionPreset[] Ordered(IEnumerable<SelectionPreset> presets) =>
        presets.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    private static void CheckLength(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) > MaximumBytes)
            throw new InvalidDataException("Saved selection rules exceed 512 KiB.");
    }

    internal static SelectionPreset[] Parse(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        CheckLength(json);
        SelectionPreset[]? items;
        try { items = JsonSerializer.Deserialize<SelectionPreset[]>(json, Options); }
        catch (JsonException error) { throw new InvalidDataException("Could not read saved selection rules.", error); }
        if (items is null || items.Length > Maximum || items.Any(p => p is null))
            throw new InvalidDataException($"Use up to {Maximum} saved selection rules.");
        foreach (var item in items) item.Validate();
        if (items.DistinctBy(p => p.Id).Count() != items.Length ||
            items.DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            throw new InvalidDataException("Selection rules must have different names and identifiers.");
        return Ordered(items);
    }

    internal async Task<SelectionPreset[]> LoadAsync(CancellationToken token = default)
    {
        var json = await backend.GetSettingAsync(SettingKey, token).ConfigureAwait(false);
        return await Task.Run(() => Parse(json), token).ConfigureAwait(false);
    }

    internal Task<SelectionPreset[]> SaveAsync(SelectionPreset? original, SelectionPreset updated,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(updated);
        return ChangeAsync(original, updated, token);
    }

    internal Task<SelectionPreset[]> DeleteAsync(SelectionPreset original, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(original);
        return ChangeAsync(original, null, token);
    }

    private async Task<SelectionPreset[]> ChangeAsync(SelectionPreset? original, SelectionPreset? updated,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        updated?.Validate();
        if (original != null && updated != null && original.Id != updated.Id)
            throw new InvalidDataException("A rule cannot change its identifier.");
        using var lease = await SettingsWriteLease.AcquireAsync(SettingKey, token).ConfigureAwait(false);
        var library = (await LoadAsync(token).ConfigureAwait(false)).ToList();
        // Use value equality for the entire original, including mode, masks
        // and condition. An edit in another window must not be lost.
        if (original != null && !library.Remove(original))
            throw new InvalidOperationException("The saved rule changed. Reopen Select by rule to see the latest version.");
        if (updated != null)
        {
            if (library.Count >= Maximum) throw new InvalidDataException($"Keep up to {Maximum} saved selection rules.");
            if (library.Any(p => p.Id == updated.Id || p.Name.Equals(updated.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("That name is in use. Choose a different name or update the saved rule.");
            library.Add(updated);
        }
        var result = Ordered(library);
        var json = JsonSerializer.Serialize(result, Options);
        CheckLength(json);
        token.ThrowIfCancellationRequested();
        await backend.SetSettingAsync(SettingKey, json, token).ConfigureAwait(false);
        return result;
    }
}
