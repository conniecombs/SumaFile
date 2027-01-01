using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SimpleFile.Core;

// Keep the UI comparison in memory. Only the digest of the saved update
// documents crosses the install RPC, never another copy of the user's paths.
internal sealed record UpdateWorkspaceCheckpoint(string ProfileSha256, Func<bool> IsCurrent)
{
    internal const string Changed = "The workspace or settings changed. Check for updates again before installing.";

    internal static Task<UpdateWorkspaceCheckpoint> SaveAsync(ExplorerWorkspace workspace, CancellationToken ct)
    {
        if (workspace.FileOps is not IAtomicSettingsBackend backend)
            throw new InvalidOperationException("The update requires a transactional settings service.");
        // An independent window does not own the shared workspace layout.
        if (workspace.IsIndependentWindow) return PrepareAsync(backend, null, ct);
        workspace.Settings.LastPath = workspace.Active.Path;
        return PrepareAsync(backend, () => Capture(workspace), ct);
    }

    private static (string Key, string Value)[] Capture(ExplorerWorkspace workspace)
    {
        var settings = WorkspaceSettingsStore.Capture(workspace.Settings, workspace.PrimaryColumns,
            workspace.SecondaryColumns, workspace.ShowHiddenFiles, workspace.Bookmarks, workspace.RecentPaths);
        return [.. settings, (WorkspaceLayout.SettingsKey, JsonSerializer.Serialize(workspace.CaptureLayout()))];
    }

    internal static async Task<UpdateWorkspaceCheckpoint> PrepareAsync(IAtomicSettingsBackend backend,
        Func<(string Key, string Value)[]>? capture, CancellationToken ct)
    {
        // Capture and compare on the dispatcher. Nothing read from the UI
        // after an await is ever written back as part of this batch.
        var view = capture?.Invoke() ?? [];
        bool Unchanged() => capture is null || view.SequenceEqual(capture());
        var previous = WorkspaceSettingsStore.LastSaved(backend);
        var dirty = view.Where(item => previous.GetValueOrDefault(item.Key) != item.Value).ToArray();
        var keys = UpdateProfileSettings.Keys.Union(dirty.Select(item => item.Key), StringComparer.Ordinal).ToArray();
        var before = await backend.GetSettingsAsync(keys, ct);
        ct.ThrowIfCancellationRequested();
        UpdateProfileSettings.Verify(before);
        var after = new Dictionary<string, string?>(before, StringComparer.Ordinal);
        var changes = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in dirty)
        {
            if (!before.TryGetValue(key, out var current)) throw new InvalidDataException("Incomplete settings snapshot.");
            if (current == value) continue;
            if (current != previous.GetValueOrDefault(key)) throw new IOException(Changed);
            after[key] = changes[key] = value;
        }
        UpdateProfileSettings.Verify(after);
        if (!Unchanged() || changes.Count > 0 && !await backend.TryUpdateSettingsAsync(before, changes, ct))
            throw new IOException(Changed);
        WorkspaceSettingsStore.RecordSaved(backend, dirty);
        return new(Digest(after), Unchanged);
    }

    // Also implemented in simplefile-core/updater/profile.rs. Use UTF-8
    // byte lengths, with -1 for absent rows so empty text stays distinct.
    internal static string Digest(IReadOnlyDictionary<string, string?> values)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("SumaFile update profile v1\0"u8);
        foreach (var key in UpdateProfileSettings.Keys)
        {
            Append(key);
            Append(values[key]);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());

        void Append(string? value)
        {
            var bytes = value is null ? null : Encoding.UTF8.GetBytes(value);
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes?.Length ?? -1);
            hash.AppendData(length);
            if (bytes is not null) hash.AppendData(bytes);
        }
    }
}
