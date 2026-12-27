using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SimpleFile.Core;

// Shared only by the pilot desktop, pilot supervisor and disposable tests.
// A preparation request carries no consent and cannot select a generation.
internal sealed record PilotPreparation(string Root, string Installation, string Runtime, string Current,
    long Revision, bool IncludeData)
{
    internal const string DirectoryName = "settings-feed";
    internal const string Lease = "preparation.lock";
    internal const string Prepared = "settings-ready.bin";

    internal static string Parent(string root)
    {
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal) ||
            Path.GetFullPath(root) != root || Path.GetFileName(root) != "pilot-install" ||
            Directory.GetParent(root) is not { } parent || !parent.Name.StartsWith("sf-managed-", StringComparison.Ordinal) ||
            !string.Equals(parent.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetTempPath()),
                StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Use a disposable local pilot installation.");
        SyncPaths.VerifyRoot(root);
        return parent.FullName;
    }

    internal static PilotPreparation Capture(string root, PilotSelection state)
    {
        if (!state.AllowsLaunch || state.PortableDigest is not null || state.Registration is not null)
            throw new InvalidOperationException("Use an available managed test installation.");
        return new(root, state.InstallId, state.Runtime, state.Selected.Digest, state.Revision, state.Selected.IncludeData);
    }
}

// The report is advisory. Reviewing it requires the selected publisher,
// journal feed head, verified generation files and fresh user consent.
internal sealed record PilotPreparationReport(PilotPreparation Request, PilotRelease Release,
    string Delivery, long DownloadedBytes, long ReusedBytes)
{
    private const int MaxBytes = 32768;
    private static byte[] Purpose(string installation) => Encoding.UTF8.GetBytes("prepared-v1:" + installation);

    // The source lease serializes publishers. An unrelated or damaged record
    // belongs to the user until it can be identified. Never replace it.
    internal void Publish(string path)
    {
        var exists = !LocalCopyScope.Vacant(path);
        if (exists) _ = Open(path, Request.Installation);
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(this, PilotInstallation.Strict),
            Purpose(Request.Installation), DataProtectionScope.CurrentUser);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Oversized preparation report.");
        FileRevision.PublishPilotRecord(path, bytes, overwrite: exists);
    }

    private static PilotPreparationReport Open(string path, string installation)
    {
        using var file = FileRevision.OpenOrdinaryFile(path);
        if (!FileRevision.IsPlainInventoryFile(file.SafeFileHandle) || file.Length is <= 0 or > MaxBytes)
            throw new InvalidDataException("Invalid preparation report.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var data = ProtectedData.Unprotect(bytes, Purpose(installation), DataProtectionScope.CurrentUser);
        var report = JsonSerializer.Deserialize<PilotPreparationReport>(data, PilotInstallation.Strict);
        if (report?.Request?.Installation != installation || report.Release is null || report.DownloadedBytes < 0 ||
            report.ReusedBytes < 0 || report.Delivery is not ("existing" or "full" or "whole" or "delta"))
            throw new InvalidDataException("Unrecognized preparation report.");
        return report;
    }

    internal static PilotPreparationReport Read(string path, PilotPreparation request, PilotFeedHead head)
    {
        var report = Open(path, request.Installation);
        if (report.Request != request || report.Release.IncludeData != request.IncludeData)
            throw new InvalidDataException("The installation or component selection changed.");
        head.Require(report.Release.Snapshot());
        return report;
    }
}
