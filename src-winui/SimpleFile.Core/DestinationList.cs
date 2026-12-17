using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

/// <summary>Only paths and the identities seen when saving. A list has no source, operation or conflict policy.</summary>
internal sealed record DestinationList(Guid Id, string Name, TransferTarget[] Folders)
{
    public override string ToString() => $"{Name}  ·  {Folders.Length}";

    internal DestinationList Checked()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 80 || Name.Trim() != Name
            || Name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new InvalidDataException("Choose a list name of 1 to 80 characters.");
        if (Folders is not { Length: >= 1 and <= TransferDestinations.Maximum })
            throw new InvalidDataException("Choose between 1 and 16 destinations.");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var folder in Folders)
        {
            if (folder is not { Path.Length: > 0, Resolved.Length: > 0 }
                || TransferDestinations.Folder(folder.Path) != folder.Path || TransferDestinations.Folder(folder.Resolved) != folder.Resolved
                || !paths.Add(folder.Path))
                throw new InvalidDataException("A destination path is invalid or repeated.");
            if (folder.Identity is null) throw new InvalidDataException("A destination has no identity.");
            if (folder.Identity.Length == 0 && !OperatingSystem.IsWindows()) continue;
            var parts = folder.Identity.Split('.');
            if (parts.Length != 4 || parts.Any(part => part.Length is 0 or > 32 || !part.All(char.IsAsciiHexDigit))
                || parts[1].All(c => c == '0') || parts[2] != "0" || !identities.Add(folder.Identity))
                throw new InvalidDataException($"A folder needs a unique, stable file ID to be saved. {folder.Path}");
        }
        return this;
    }
}

internal sealed class DestinationLists(ISettingsBackend backend)
{
    internal const string SettingKey = "transfer.destinations.v1";
    internal const int Maximum = 64;
    private const int MaxBytes = 2 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 5,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static DestinationList[] Ordered(IEnumerable<DestinationList> lists) =>
        lists.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();

    private static void CheckSize(string value)
    {
        if (Encoding.UTF8.GetByteCount(value) > MaxBytes)
            throw new InvalidDataException("Saved destinations exceed 2 MiB.");
    }

    internal static DestinationList[] Parse(string? value)
    {
        if (string.IsNullOrEmpty(value)) return [];
        CheckSize(value);
        DestinationList[]? items;
        try { items = JsonSerializer.Deserialize<DestinationList[]>(value, Json); }
        catch (JsonException ex) { throw new InvalidDataException("Cannot read the saved destination lists.", ex); }
        if (items is null || items.Length > Maximum || items.Any(i => i is null))
            throw new InvalidDataException("Invalid destination lists.");
        foreach (var item in items) item.Checked();
        if (items.DistinctBy(item => item.Id).Count() != items.Length ||
            items.DistinctBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            throw new InvalidDataException("Two destination lists have the same name or ID.");
        return Ordered(items);
    }

    // Reading or previewing a list never contacts the destinations.
    internal async Task<DestinationList[]> LoadAsync(CancellationToken token = default)
    {
        var value = await backend.GetSettingAsync(SettingKey, token).ConfigureAwait(false);
        return await Task.Run(() => Parse(value), token).ConfigureAwait(false);
    }

    internal async Task<DestinationList[]> SaveAsync(string name, TransferDestinations plan, CancellationToken token = default)
    {
        var item = new DestinationList(Guid.NewGuid(), name.Trim(), plan.Targets.ToArray()).Checked();
        await Task.WhenAll(item.Folders.Select(t => t.RequireCurrentAsync(token))).ConfigureAwait(false);
        return await UpdateAsync(item, false, token).ConfigureAwait(false);
    }

    internal Task<DestinationList[]> RemoveAsync(DestinationList item, CancellationToken token = default) =>
        UpdateAsync(item, true, token);

    private async Task<DestinationList[]> UpdateAsync(DestinationList list, bool remove, CancellationToken token)
    {
        using var lease = await SettingsWriteLease.AcquireAsync(SettingKey, token).ConfigureAwait(false);
        var items = (await LoadAsync(token).ConfigureAwait(false)).ToList();
        if (remove)
        {
            if (items.RemoveAll(item => item.Id == list.Id && item.Name == list.Name && item.Folders.SequenceEqual(list.Folders)) != 1)
                throw new InvalidOperationException("That list changed. Reopen Saved lists and try again.");
        }
        else
        {
            if (items.Count >= Maximum) throw new InvalidDataException($"Keep up to {Maximum} destination lists.");
            if (items.Any(item => item.Name.Equals(list.Name, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("A list with this name already exists. Choose another name.");
            items.Add(list);
        }
        var data = JsonSerializer.Serialize(items, Json);
        CheckSize(data);
        token.ThrowIfCancellationRequested();
        await backend.SetSettingAsync(SettingKey, data, token).ConfigureAwait(false);
        return Ordered(items);
    }
}
