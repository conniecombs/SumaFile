using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal sealed record EngineFolderReview(string Source, string Destination, string Revision,
    string SourceParent, string DestinationParent);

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
                return InspectFolder(source, target);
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

    private static EngineFolderReview InspectFolder(string source, string target)
    {
        const FileAttributes unsafeFlags = FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline;
        if ((File.GetAttributes(source) & unsafeFlags) != 0)
            throw new IOException("Choose an ordinary input folder.");
        if (!LocalCopyScope.Vacant(target)) throw new IOException("The output name is already in use.");
        return new(source, target, FileRevision.Read(source), LocalCopyScope.Identity(source), LocalCopyScope.Identity(target));
    }

    private async Task<LocalCopyReceipt> CreateReviewedFolderAsync(EngineFolderReview review, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        await using var session = await PilotRuntime.ConnectAsync(_build.Root, _profile, token);
        var admission = await session.Client.GetLocalCopyAdmissionAsync(token);
        if (session.EngineId != _engine || session.Epoch != _epoch || admission.Epoch != _epoch ||
            admission.Frozen || admission.CapacityBlock is not null)
            throw new IOException("The engine changed or stopped accepting work. Check the copy window.");
        RequireOwner();
        using var held = LocalCopyScope.Hold(_profile, review.Source, Path.GetDirectoryName(review.Destination)!);
        if (InspectFolder(review.Source, review.Destination) != review)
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
