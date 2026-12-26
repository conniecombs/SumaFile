using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// What "Download and install" asks before it runs the setup. The setup closes SumaFile and the file service, so
/// transfers that are running or waiting stop with it; the user says yes to that first.
/// </summary>
public static class UpdateInstallGuard
{
    // Snapshot the exact values from the check. Older manifests can omit
    // the channel. The service revalidates the package and its signature.
    public static UpdateOffer? Capture(UpdateInfo update)
    {
        if (!update.Installable || string.IsNullOrWhiteSpace(update.Version)
            || (update.Channel is not null && string.IsNullOrWhiteSpace(update.Channel))
            || update.Url is not { } address
            || !Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps
            || update.Sha256 is not { Length: 64 } hash || !hash.All(char.IsAsciiHexDigit)
            || update.Size is not ulong size || size == 0 || size > long.MaxValue)
            return null;

        return new UpdateOffer(update.Version, update.Channel, address, hash, (long)size);
    }

    /// <summary>The question to ask, or null when no transfer is running or waiting and nothing needs asking.</summary>
    public static string? ConfirmText(int active, int queued)
    {
        if (active <= 0 && queued <= 0)
        {
            return null;
        }

        var parts = new List<string>(2);
        if (active > 0) parts.Add(active == 1 ? "1 transfer is running" : $"{active} transfers are running");
        if (queued > 0)
        {
            var noun = active > 0 ? string.Empty : queued == 1 ? " transfer" : " transfers";
            parts.Add(queued == 1 ? $"1{noun} is waiting" : $"{queued}{noun} are waiting");
        }
        return string.Join(" and ", parts)
            + ". Installing the update closes SumaFile and stops them. Large files that were being copied are kept, "
            + "and SumaFile offers to continue them when it opens again.";
    }
}
