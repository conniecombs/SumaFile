namespace SimpleFile.Core;

internal sealed record SavedDocument(string Path, string Revision);

/// <summary>A report is published only when complete. Never replace an existing document.</summary>
internal static class NewReport
{
    public static string Write(string folder, string stem, string extension, Action<Stream> write, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var name = $"{stem} {DateTime.Now:yyyy-MM-dd HHmmss} {Guid.NewGuid().ToString("N")[..8]}";
        return WriteAt(Path.Combine(folder, name + extension), write, token);
    }

    internal static string WriteAt(string path, Action<Stream> write, CancellationToken token) =>
        PublishDocument(path, write, token, captureRevision: false).Path;

    internal static SavedDocument PublishDocument(string path, Action<Stream> write, CancellationToken token,
        bool captureRevision = true)
    {
        token.ThrowIfCancellationRequested();
        var target = Path.GetFullPath(path);
        TransferArtifacts.RequireOrdinaryPath(target);
        var folder = Path.GetDirectoryName(target) ?? throw new InvalidDataException("Specify a report folder.");
        var stage = Path.Combine(folder, $".sumafile-report-{Guid.NewGuid():N}.tmp");
        string identity = "";
        using (var handle = FileRevision.CreateReport(stage))
        {
            var file = handle.SafeFileHandle;
            try
            {
                write(handle);
                handle.Flush(flushToDisk: true);
                token.ThrowIfCancellationRequested();
                if (captureRevision) identity = FileRevision.ReadIdentity(handle);
                FileRevision.RenameHeld(file, stage, target);
            }
            catch
            {
                FileRevision.DiscardReport(file, stage);
                throw;
            }
        }

        // Close the writer first so the timestamp used for Undo has settled.
        var revision = captureRevision ? FileRevision.Read(target) : "";
        if (OperatingSystem.IsWindows() && (identity.Length == 0 || !revision.StartsWith(identity, StringComparison.Ordinal)))
            revision = "";
        return new(path, revision);
    }
}
