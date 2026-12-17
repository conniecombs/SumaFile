using System.Globalization;

namespace SimpleFile.Core;

/// <summary>
/// A watcher notification can arrive after a fast return to a cached page.
/// Confirm the original file IDs and timestamps independently on a bounded
/// worker. Failure to read metadata never prevents opening the folder.
/// </summary>
internal static class PositionVersions
{
    internal static async Task<string[]?> CaptureAsync(SelectionMark[] entries, CancellationToken token = default)
    {
        if (entries.Length == 0) return [];
        try
        {
            return await PathProbe.Shared.RunAsync<string[]?>(entries[0].Path, ct =>
            {
                var versions = new string[entries.Length];
                for (int i = 0; i < entries.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var item = entries[i];
                    var revision = FileRevision.Read(item.Path);
                    if (revision.Length == 0) return Task.FromResult<string[]?>(null);
                    if (OperatingSystem.IsWindows())
                    {
                        var parts = revision.Split('.');
                        if (parts.Length != 6 || !ulong.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bytes)
                            || bytes != item.Size) return Task.FromResult<string[]?>(null);
                        // Directory modification time follows changes to children.
                        if (item.Directory) revision = string.Join('.', parts, 0, 4);
                    }
                    versions[i] = revision;
                }
                return Task.FromResult<string[]?>(versions);
            }, TimeSpan.FromMilliseconds(900), token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    internal static async Task<bool> UnchangedAsync(FolderPosition position, CancellationToken token)
    {
        if (position.Selection.Length == 0) return true;
        if (position.Versions is null || await position.Versions.WaitAsync(token).ConfigureAwait(false) is not { } before)
            return false;
        var current = await CaptureAsync(position.Selection, token).ConfigureAwait(false);
        return current is not null && before.SequenceEqual(current, StringComparer.Ordinal);
    }
}
