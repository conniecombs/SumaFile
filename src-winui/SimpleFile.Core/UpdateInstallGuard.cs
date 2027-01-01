using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// The checked offer and local work that prevents a voluntary update shutdown.
/// </summary>
public static class UpdateInstallGuard
{
    // Called by the ordinary desktop and by the isolated legacy profile
    // rehearsal. Neither entry point accepts an arbitrary queue path.
    public static Task<string> VerifySavedTransfersAsync(CancellationToken ct) => Task.Run(() => SavedTransfers(ct), ct);

    private static string SavedTransfers(CancellationToken ct)
    {
        var data = Path.TrimEndingDirectorySeparator(SumaFilePaths.DataDirectory);
        if (data.Length < 3 || !char.IsAsciiLetter(data[0]) || data[1] != ':' || data[2] != '\\'
            || new System.IO.DriveInfo(data[..3]).DriveType is not (DriveType.Fixed or DriveType.Removable))
            throw new InvalidDataException(UpdateTransferCheckpoint.Unavailable);
        BackgroundRelease.RequireOrdinary();
        return UpdateTransferCheckpoint.Capture(data, ct);
    }

    internal static void VerifyStoppedProfile(string metadata, string checkpoint, CancellationToken ct)
    {
        if (checkpoint.Length != 128 || !checkpoint.All(char.IsAsciiHexDigitLower) ||
            UpdateSettingsCheckpoint.Digest(metadata, ct) != checkpoint[..64] ||
            SavedTransfers(ct) != checkpoint[64..])
            throw new InvalidDataException("The new desktop cannot verify the saved workspace and transfers.");
    }

    // Snapshot the exact values from the check. Older manifests can omit
    // the channel. The service revalidates the package and its signature.
    public static UpdateOffer? Capture(UpdateInfo update)
    {
        if (!update.Installable || string.IsNullOrWhiteSpace(update.Version)
            || (update.Channel is not null && string.IsNullOrWhiteSpace(update.Channel))
            || update.Url is not { } address
            || !Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || update.Sha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit)
            || update.InstallationSha256 is not { Length: 64 } source || !source.All(char.IsAsciiHexDigitLower)
            || update.Size is not ulong size || size == 0 || size > long.MaxValue)
            return null;

        return new UpdateOffer(update.Version, update.Channel, address, hash, (long)size)
        {
            InstallationSha256 = source,
        };
    }

    public static string? TransferBlock(int active, int queued)
    {
        if (active < 0 || queued < 0) return "Couldn’t confirm transfer status. Check again before updating.";
        if (active == 0 && queued == 0) return null;

        var parts = new List<string>(2);
        if (active > 0) parts.Add(active == 1 ? "1 transfer is running" : $"{active} transfers are running");
        if (queued > 0)
        {
            var noun = active > 0 ? string.Empty : queued == 1 ? " transfer" : " transfers";
            parts.Add(queued == 1 ? $"1{noun} is waiting" : $"{queued}{noun} are waiting");
        }
        return string.Join(" and ", parts)
            + ". Finish or cancel transfers before installing the update.";
    }
}
