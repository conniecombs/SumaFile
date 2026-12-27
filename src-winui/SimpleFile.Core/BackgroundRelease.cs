using System.Security.Cryptography;
using System.Text;

namespace SimpleFile.Core;

// The account-wide handle disappears on a reboot or a loss of every process.
// A prepared queue may return to ordinary writers only after a verified stop.
// The supervisor replaces the protected registration BEFORE releasing its
// child, invalidating the last release even if an old file survives a crash.
internal static class BackgroundRelease
{
    private const string Release = "ordinary-release.sha256";

    internal static void Publish(string profile, string generation)
    {
        // Called under all three leases (launch, supervisor and Explorer).
        BackgroundTransfers.RequireProfile(profile);
        if (PilotEndpoint.Read(profile, generation) is not { Retired: true, LastExitCode: 0, Epoch.Length: > 0 })
            throw new IOException("The background session did not stop cleanly.");
        FileRevision.PublishPilotRecord(Path.Combine(profile, Release), Fingerprint(profile));
    }

    // Called only after taking the incompatible ordinary mode handle. A
    // missing profile inside an existing workspace is never a fresh start.
    internal static void RequireOrdinary()
    {
        var profile = BackgroundTransfers.Profile;
        var workspace = Path.GetDirectoryName(profile)!;
        try { _ = File.GetAttributes(workspace); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return; }
        try
        {
            BackgroundTransfers.RequireProfile(profile);
            var expected = Fingerprint(profile);
            using var proof = FileRevision.OpenOrdinaryFile(Path.Combine(profile, Release));
            var bytes = new byte[expected.Length];
            if (proof.Length == bytes.Length)
            {
                proof.ReadExactly(bytes);
                if (bytes.AsSpan().SequenceEqual(expected) &&
                    PilotEndpoint.Read(profile, "") is { Retired: true, LastExitCode: 0, Epoch.Length: > 0 })
                    return;
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or CryptographicException
            or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            throw new IOException("Reopen background transfers to check the last session.", e);
        }
        throw new IOException("Reopen background transfers and stop the session before using ordinary commands.");
    }

    private static byte[] Fingerprint(string profile)
    {
        using var file = FileRevision.OpenOrdinaryFile(Path.Combine(profile, PilotEndpoint.RecordName));
        if (file.Length is <= 0 or > 16384) throw new IOException("Invalid background registration.");
        return Encoding.ASCII.GetBytes(Convert.ToHexStringLower(SHA256.HashData(file)));
    }
}
