using System.Runtime.InteropServices;
using System.Security.Cryptography;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed record EngineFolderReview(string Source, string Destination, string Revision,
    string SourceParent, string DestinationParent, string ChildNamesHash)
{
    internal static EngineFolderReview Capture(string source, string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        const FileAttributes unsafeFlags = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline;
        if ((File.GetAttributes(source) & unsafeFlags) != 0)
            throw new IOException("Choose an ordinary input folder.");
        if (!LocalCopyScope.Vacant(target)) throw new IOException("The output name is already in use.");
        var parents = TransferParents.Read(source, target);
        parents.RequireFolderDrives(source, target);

        // NTFS can give two directory changes the same timestamp. Compare the immediate
        // names as well, without opening children, descending into links or retaining a list.
        var revision = FileRevision.Read(source);
        using var names = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            ct.ThrowIfCancellationRequested();
            names.AppendData(MemoryMarshal.AsBytes(Path.GetFileName(entry.AsSpan())));
            names.AppendData([0, 0]); // A UTF-16 NUL cannot occur in a filename.
        }
        if (revision.Length == 0 || FileRevision.Read(source) != revision)
            throw new IOException("The input folder changed while it was being checked.");
        return new(source, target, revision, parents.Source, parents.Destination,
            Convert.ToHexString(names.GetHashAndReset()));
    }
}

internal sealed partial class ExplorerEngineRoute
{
    // This single directory operation has no transfer queue of its own.
    // Never hold a file-system lock while waiting for the user's decision.
    internal async Task<LocalCopyReceipt?> CreateFolderAsync(string source, string destinationFolder,
        Func<EngineFolderReview, Task<bool>> confirm, Func<bool> stillCurrent)
    {
        var target = Path.Combine(destinationFolder, Path.GetFileName(source));
        LocalCopyPilot.RequireFolderPair(_profile, source, target);
        if (Interlocked.Exchange(ref _preparing, 1) != 0)
            throw new InvalidOperationException("Wait for the previous selection to finish checking.");
        try
        {
            using var participant = _participant.Hold();
            var ct = _detached.Token;
            var selection = await Task.Run(() =>
            {
                RequireOwner();
                if (!PilotInstallation.SupportsFolderCreation(_profile))
                    throw new InvalidDataException("This installation cannot read folder creation tickets.");
                using var held = LocalCopyScope.Hold(_profile, source, destinationFolder);
                return EngineFolderReview.Capture(source, target, ct);
            }, ct);
            RequireCurrent();
            if (!await confirm(selection)) return null;
            RequireCurrent();
            return await Task.Run(() => CreateReviewedFolderAsync(selection, ct), ct);

            void RequireCurrent()
            {
                ct.ThrowIfCancellationRequested();
                if (!stillCurrent())
                    throw new InvalidOperationException("The selection changed. Review the folder again.");
            }
        }
        finally { Volatile.Write(ref _preparing, 0); }
    }

    private async Task<LocalCopyReceipt> CreateReviewedFolderAsync(EngineFolderReview review, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        await using var session = await PilotRuntime.ConnectPinnedAsync(_build, _profile, token);
        return await SubmitReviewedFolderAsync(session, review, token);
    }

    private async Task<LocalCopyReceipt> SubmitReviewedFolderAsync(PilotSession session, EngineFolderReview review,
        CancellationToken token)
    {
        var admission = await session.Client.GetLocalCopyAdmissionAsync(token);
        if (session.EngineId != _engine || session.Epoch != _epoch || admission.Epoch != _epoch ||
            admission.Frozen || admission.CapacityBlock is not null)
            throw new IOException("The engine changed or stopped accepting work. Check the copy window.");
        RequireOwner();
        using var held = LocalCopyScope.Hold(_profile, review.Source, Path.GetDirectoryName(review.Destination)!);
        if (EngineFolderReview.Capture(review.Source, review.Destination, token) != review)
            throw new IOException("A reviewed folder changed. Check both locations.");
        token.ThrowIfCancellationRequested();
        var id = LocalCopyPilot.ReserveFolder(_profile, review.Source, review.Destination, review.Revision);
        try
        {
            return await LocalCopyPilot.SubmitFolderAsync(session.Client, _profile, id, _epoch, token);
        }
        catch (Exception error)
        {
            throw new IOException($"Folder creation was not confirmed. Check output and recent transfers before retrying. Reference {id:N}.", error);
        }
    }
}
