using System.Text.Json;

namespace SimpleFile.Core;

public sealed record SettingsChange(string Key, string? Before, string? After, bool? MatchesImport = null);

/// <summary>A validated file and the store snapshot the user compared it with. Only changed keys are selectable.</summary>
public sealed class SettingsImportReview
{
    internal SettingsImportReview(SettingsArchiveRead file, IReadOnlyDictionary<string, string?> snapshot)
    {
        Snapshot = snapshot;
        Error = file.Error;
        Skipped = file.Skipped;
        Unknown = file.Unknown;
        Changes = file.Accepted
            .Where(pair => pair.Value != snapshot.GetValueOrDefault(pair.Key))
            .Select(pair => new SettingsChange(pair.Key, snapshot.GetValueOrDefault(pair.Key), pair.Value))
            .OrderBy(change => change.Key, StringComparer.Ordinal).ToList().AsReadOnly();
        Unchanged = file.Accepted.Count - Changes.Count;
    }

    internal IReadOnlyDictionary<string, string?> Snapshot { get; }
    public string? Error { get; }
    public IReadOnlyList<SettingsChange> Changes { get; }
    public IReadOnlyList<SettingsSkipped> Skipped { get; }
    public int Unknown { get; }
    public int Unchanged { get; }
}

public static partial class SettingsArchive
{
    // A property avoids relying on the order of field initializers in partial classes.
    private static string[] RecoveryKeys => [.. Keys, BackupKey, UnfinishedKey];

    public static async Task<SettingsImportReview> ReviewAsync(ISettingsBackend backend,
        string? json, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ct.ThrowIfCancellationRequested();
        var file = Read(json);
        var snapshot = file.Accepted.Count == 0
            ? new Dictionary<string, string?>()
            : await backend.GetSettingsAsync(RecoveryKeys, ct).ConfigureAwait(false);
        return new SettingsImportReview(file, snapshot);
    }

    public static Task<SettingsImportResult> ApplyReviewedAsync(FileOperationService backend, SettingsImportReview review,
        IEnumerable<string> selectedKeys, string appVersion, DateTimeOffset when, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(selectedKeys);
        ct.ThrowIfCancellationRequested();
        var selected = selectedKeys.ToHashSet(StringComparer.Ordinal);
        var values = review.Changes.Where(change => selected.Contains(change.Key))
            .ToDictionary(change => change.Key, change => change.After!, StringComparer.Ordinal);
        if (review.Error is not null || selected.Count != values.Count || values.Count == 0)
            return Task.FromResult(new SettingsImportResult(review.Error ?? "Choose changes from the reviewed file.",
                0, review.Skipped, review.Unknown));
        var file = new SettingsArchiveRead { Accepted = values, Skipped = review.Skipped, Unknown = review.Unknown };
        return ImportBatchAsync(backend, review.Snapshot, file, appVersion, when, ct);
    }

    private static async Task<SettingsImportResult> ImportBatchAsync(IAtomicSettingsBackend backend,
        IReadOnlyDictionary<string, string?> held, SettingsArchiveRead file, string appVersion,
        DateTimeOffset when, CancellationToken ct)
    {
        var changes = file.Accepted.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);
        var previous = held.GetValueOrDefault(BackupKey);
        if (held.GetValueOrDefault(UnfinishedKey) != "1" || ReadUndo(previous) is null)
        {
            // Preserve absent keys as absent. Unrelated settings must survive an undo, even after a restart.
            var keys = changes.Keys.Order(StringComparer.Ordinal).ToArray();
            var before = keys.ToDictionary(key => key, key => held.GetValueOrDefault(key), StringComparer.Ordinal);
            var hashes = file.Accepted.ToDictionary(pair => pair.Key, pair => Fingerprint(pair.Value), StringComparer.Ordinal);
            previous = WriteValues(before, appVersion, when, keys, hashes);
            if (ReadUndo(previous) is null)
                return new("SumaFile could not make a usable undo copy. No settings were imported.", 0, file.Skipped, file.Unknown);
        }
        changes[BackupKey] = previous;
        changes[UnfinishedKey] = null;
        var expected = changes.Keys.ToDictionary(key => key, key => held.GetValueOrDefault(key), StringComparer.Ordinal);
        if (BindingConflict(expected, changes, held) is { } problem)
            return new(problem, 0, file.Skipped, file.Unknown);
        if (!await CommitBatchAsync(backend, expected, changes, ct).ConfigureAwait(false))
            return new("Settings changed in another window. Review the file again. No settings were imported.",
                0, file.Skipped, file.Unknown);
        return new(null, file.Accepted.Count, file.Skipped, file.Unknown);
    }

    private static async Task<bool> CommitBatchAsync(IAtomicSettingsBackend backend, Dictionary<string, string?> expected,
        Dictionary<string, string?> changes, CancellationToken ct)
    {
        // A library editor may have obtained its write lease and read the old value before review began.
        // Take the same leases in a consistent order, then compare the values in the SQLite transaction.
        var leases = new List<FileStream>();
        try
        {
            foreach (var key in changes.Keys.Order(StringComparer.Ordinal))
            {
                if (key is Workflow.SettingKey or SyncPair.SettingKey or RenamePreset.SettingKey or SelectionPresets.SettingKey)
                    leases.Add(await SettingsWriteLease.AcquireAsync(key, ct).ConfigureAwait(false));
            }
            return await backend.TryUpdateSettingsAsync(expected, changes, ct).ConfigureAwait(false);
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }
    }

    private static (SettingsArchiveRead File, IReadOnlyList<string> Keys)? ReadUndo(string? json)
    {
        var before = Read(json);
        if (before.Error is not null) return null;
        using var doc = JsonDocument.Parse(json!);
        // Older copies were full snapshots. Some keys may have become obsolete since they were written.
        if (!doc.RootElement.TryGetProperty("undoKeys", out var list))
            return (before, Keys.Except(before.Skipped.Select(item => item.Key), StringComparer.Ordinal).ToArray());
        if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is 0 ||
            list.GetArrayLength() > Keys.Count || before.Skipped.Count != 0 || before.Unknown != 0) return null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } key ||
                !ByKey.ContainsKey(key) || !keys.Add(key)) return null;
        }
        if (before.Accepted.Keys.Any(key => !keys.Contains(key))) return null;
        return (before, keys.ToArray());
    }

    private static async Task<bool> UndoBatchAsync(IAtomicSettingsBackend backend, CancellationToken ct)
    {
        if (await ReviewUndoAsync(backend, ct).ConfigureAwait(false) is not { } review) return false;
        await RestoreReviewedAsync(backend, review, review.Changes.Select(row => row.Key), ct).ConfigureAwait(false);
        return true;
    }
}
