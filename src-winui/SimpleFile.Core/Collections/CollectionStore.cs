using System.Text;
using System.Text.Json;

namespace SimpleFile.Core;

/// <summary>SQLite publishes one complete library. A stale window cannot overwrite another's edits.</summary>
public sealed class CollectionStore(ISettingsBackend backend)
{
    public const string SettingKey = "library.collections.v1";
    private const int MaximumBytes = 28 * 1024 * 1024;
    private const int MaximumCount = 256;

    public async Task<FileCollection[]> LoadAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var value = await backend.GetSettingAsync(SettingKey, token).ConfigureAwait(false);
        if (string.IsNullOrEmpty(value)) return [];
        return await Task.Run(() => Parse(value), token).ConfigureAwait(false);
    }

    internal static FileCollection[] Parse(string value)
    {
        if (Encoding.UTF8.GetByteCount(value) > MaximumBytes) throw TooLarge();
        var saved = JsonSerializer.Deserialize<FileCollection[]>(value, FileCollection.Json);
        if (saved is null || saved.Length > MaximumCount || saved.Any(item => item is null || item.Revision == Guid.Empty))
            throw new InvalidDataException("The collections library is incomplete.");
        var items = saved.Select(item => item.Checked()).OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        if (items.DistinctBy(item => item.Id).Count() != items.Length ||
            items.DistinctBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            throw new InvalidDataException("Two saved collections have the same name or ID.");
        return items;
    }

    public Task<FileCollection[]> SaveAsync(FileCollection collection, CancellationToken token = default) =>
        UpdateAsync(collection, false, token);

    public Task<FileCollection[]> DeleteAsync(FileCollection collection, CancellationToken token = default) =>
        UpdateAsync(collection, true, token);

    private static InvalidDataException TooLarge() =>
        new("The collections library exceeds 28 MiB. Export and remove an older collection to make space.");

    private async Task<FileCollection[]> UpdateAsync(FileCollection collection, bool remove, CancellationToken token)
    {
        using var lease = await SettingsWriteLease.AcquireAsync(SettingKey, token).ConfigureAwait(false);
        var items = (await LoadAsync(token).ConfigureAwait(false)).ToList();
        var data = await Task.Run(() =>
        {
            var current = items.Find(item => item.Id == collection.Id);
            if (current is null ? remove || collection.Revision != Guid.Empty : current.Revision != collection.Revision)
                throw new InvalidOperationException("This collection changed in another window. Reopen Collections and try again.");
            if (current is not null) items.Remove(current);
            if (!remove)
            {
                var next = collection.Checked() with { Revision = Guid.NewGuid() };
                if (items.Count >= MaximumCount) throw new InvalidDataException("Keep up to 256 collections.");
                if (items.Any(item => item.Name.Equals(next.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Choose a different name. A collection with this name already exists.");
                items.Add(next);
            }
            var json = JsonSerializer.Serialize(items, FileCollection.Json);
            if (Encoding.UTF8.GetByteCount(json) > MaximumBytes) throw TooLarge();
            return json;
        }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        await backend.SetSettingAsync(SettingKey, data, token).ConfigureAwait(false);
        return items.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
