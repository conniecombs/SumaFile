using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SimpleFile.Core;

/// <summary>Every restore choice is tied to the settings and the undo copy the user actually saw.</summary>
internal sealed record SettingsUndoReview(
    IReadOnlyDictionary<string, string?> Snapshot,
    IReadOnlyList<string> Keys,
    IReadOnlyList<SettingsChange> Changes,
    IReadOnlyDictionary<string, string> AppliedHashes,
    string AppVersion)
{
    internal int Unchanged => Keys.Count - Changes.Count;
}

public static partial class SettingsArchive
{
    // Only the previous values are needed for restoration. Keep a digest of each value imported
    // so a later edit is detectable without copying another complete settings file into the store.
    private static string Fingerprint(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static async Task<SettingsUndoReview?> ReviewUndoAsync(ISettingsBackend backend,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var held = await backend.GetSettingsAsync(RecoveryKeys, ct).ConfigureAwait(false);
        var saved = held.GetValueOrDefault(BackupKey);
        if (ReadUndo(saved) is not { } undo) return null;
        using var document = JsonDocument.Parse(saved!);
        var root = document.RootElement;
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("appliedHashes", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in undo.Keys)
                if (map.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: 64 } hash && hash.All(char.IsAsciiHexDigit))
                    hashes[key] = hash;
        }

        var version = root.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.String
            ? app.GetString() ?? "" : "";
        var rows = new List<SettingsChange>();
        foreach (var key in undo.Keys.Order(StringComparer.Ordinal))
        {
            var current = held.GetValueOrDefault(key);
            var restore = undo.File.Accepted.GetValueOrDefault(key);
            if (current == restore) continue;
            // Old backups have no fingerprint. They can be reviewed but never start checked.
            bool? matches = hashes.TryGetValue(key, out var hash)
                ? current is not null && Fingerprint(current) == hash : null;
            rows.Add(new(key, current, restore, matches));
        }
        return new(held, undo.Keys, rows.AsReadOnly(), hashes, version);
    }

    /// <summary>Restore checked values and keep a smaller undo copy for the remaining changes in one transaction.</summary>
    internal static async Task<int> RestoreReviewedAsync(IAtomicSettingsBackend backend, SettingsUndoReview review,
        IEnumerable<string> selectedKeys, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var selected = selectedKeys.ToHashSet(StringComparer.Ordinal);
        var changes = review.Changes.Where(row => selected.Contains(row.Key))
            .ToDictionary(row => row.Key, row => row.After, StringComparer.Ordinal);
        if (selected.Count != changes.Count || (selected.Count == 0 && review.Changes.Count > 0))
            throw new InvalidDataException("Choose settings from the restore review.");

        var remaining = review.Changes.Where(row => !selected.Contains(row.Key)).ToArray();
        string? next = null;
        if (remaining.Length > 0)
        {
            var values = remaining.ToDictionary(row => row.Key, row => row.After, StringComparer.Ordinal);
            var hashes = review.AppliedHashes.Where(pair => values.ContainsKey(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
            next = WriteValues(values, review.AppVersion, DateTimeOffset.Now, [.. values.Keys], hashes);
            if (ReadUndo(next) is null) throw new IOException("Could not preserve the remaining settings. Nothing was restored.");
        }

        changes[BackupKey] = next;
        changes[UnfinishedKey] = null;
        // Check even rows already equal to the prior value. A racing edit must not silently lose its undo copy.
        var held = review.Snapshot;
        var expected = review.Keys.Append(BackupKey).Append(UnfinishedKey)
            .ToDictionary(key => key, key => held.GetValueOrDefault(key), StringComparer.Ordinal);
        if (BindingConflict(expected, changes, held) is { } problem) throw new IOException(problem);
        if (!await CommitBatchAsync(backend, expected, changes, ct).ConfigureAwait(false))
            throw new IOException("Settings changed in another window. Review the changes again.");
        return remaining.Length;
    }
}
