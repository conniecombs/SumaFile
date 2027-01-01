namespace SimpleFile.Core;

internal sealed record EngineTreeReview(string Source, string Destination, IReadOnlyList<string> NewFolders,
    IReadOnlyList<string> Sources);

internal sealed class EngineFolderRequest(Func<EngineTreeReview, Task<bool>> confirm, IProgress<int>? progress = null)
{
    internal Func<EngineTreeReview, Task<bool>> Confirm { get; } = confirm;
    internal int Created { get; private set; }

    internal void RecordCreation()
    {
        Created++;
        progress?.Report(Created);
    }
}

internal sealed partial class ExplorerEngineRoute
{
    private sealed record Branch(string Source, string Destination, string Revision, string? Existing,
        string From, string? To)
    {
        internal bool Missing => Existing is null;
    }

    private sealed record SelectionBatch(List<Selection> Files, Branch[] Branches)
    {
        internal bool SameSelection(SelectionBatch other) =>
            Files.SequenceEqual(other.Files) && Branches.SequenceEqual(other.Branches);

        internal EngineTreeReview Review() => new(Branches[0].Source, Branches[0].Destination,
            Branches.Where(branch => branch.Missing).Select(branch => branch.Destination).ToArray(),
            Files.Select(file => file.Source).ToArray());
    }

    private static IOException ChangedSelection() =>
        new("The selection changed during review. Check both folders and try again.");

    // A missing parent has no identity yet. Such an entry can be reviewed
    // but must never be enqueued until a receipt and a live pin bind it.
    private static Selection InspectPendingFile(string source, string folder, bool move)
    {
        using var input = FileRevision.OpenOrdinaryFile(source);
        return new(source, folder, InspectRevision(input, source, move), LocalCopyScope.Identity(source),
            "", null, false, false);
    }

    private async Task<List<Selection>> CreateBranchesAsync(SelectionBatch reviewed, TransferTarget? chosen,
        Func<LocalCopyScope, CancellationToken, SelectionBatch> inspect, EngineFolderRequest request, bool move, CancellationToken ct)
    {
        RequireOwner();
        var top = reviewed.Branches[0];
        using var pins = LocalCopyScope.Hold(_profile, top.Source, Path.GetDirectoryName(top.Destination)!);
        if (chosen is not null) await chosen.RequireCurrentAsync(ct);
        // Keep the revalidated parents pinned for the entire write phase.
        // A directory that appeared during either dialog belongs to someone else.
        if (!reviewed.SameSelection(inspect(pins, ct))) throw ChangedSelection();

        using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connect.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await using var session = await PilotRuntime.ConnectPinnedAsync(_build, _profile, connect.Token);
            // Ordinal source order visits each parent before any child. Each
            // creation is independently journaled. Never recursively undo a
            // partial result, since a new directory can already contain user data.
            foreach (var branch in reviewed.Branches)
            {
                ct.ThrowIfCancellationRequested();
                if (!branch.Missing) continue;
                var selection = EngineFolderReview.Capture(branch.Source, branch.Destination, ct);
                if (selection.Revision != branch.Revision || selection.SourceParent != branch.From ||
                    branch.To is not null && selection.DestinationParent != branch.To)
                    throw ChangedSelection();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                var receipt = await SubmitReviewedFolderAsync(session, selection, deadline.Token);
                if (receipt is not { Status: "completed", Reason: "folderCreated", Revision: { } created })
                    throw new IOException($"Check folder {branch.Destination} and operation {receipt.OperationId}.");
                request.RecordCreation();
                pins.Pin(branch.Destination);
                if (!FileRevision.SameFolder(branch.Destination, created))
                    throw new IOException($"The new folder changed. Check {branch.Destination}.");
            }

            // The current path must still refer to the folder just created.
            // Never adopt a newly occupied file name, even as a Skip.
            var bound = new List<Selection>(reviewed.Files.Count);
            foreach (var file in reviewed.Files)
            {
                ct.ThrowIfCancellationRequested();
                var expected = file.To.Length == 0 ? file with { To = LocalCopyScope.Identity(file.Target) } : file;
                if (expected.AcrossVolumes != file.AcrossVolumes || InspectFile(file.Source, file.Folder, move) != expected)
                    throw ChangedSelection();
                bound.Add(expected);
            }
            return bound;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or InvalidOperationException or OperationCanceledException)
        {
            throw new IOException($"Confirmed {request.Created} new folders. Check the output and recent transfers before retrying. {error.Message}", error);
        }
    }
}
