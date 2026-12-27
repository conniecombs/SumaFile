using System.Security.Cryptography;
using System.Text.Json;

namespace SimpleFile.Core;

internal sealed partial class ExplorerEngineRoute
{
    private sealed record SelectionReview(Func<EngineConflictReview, Task<bool>>? Conflict,
        Func<IReadOnlyList<EngineMoveItem>, Task<bool>>? Move, Func<bool>? Current,
        EngineFolderRequest? Folders = null, BackgroundConflict? Interrupted = null);

    internal Task<TransferOperationViewModel[]> ReviewInterruptedAsync(TransferManagerViewModel manager,
        BackgroundConflict interrupted, Func<EngineConflictReview, Task<bool>> review, Func<bool> current,
        EngineFolderRequest? folders = null)
    {
        if (Browser is null || interrupted.Input != Input || interrupted.Destination != Output ||
            interrupted.Tree != (folders is not null) || !current())
            throw ChangedSelection();
        var decisions = new SelectionReview(review, null, current, folders, interrupted);
        return interrupted.Tree
            ? PrepareFolderAsync(manager, interrupted.Sources.Single(), Output, null, decisions)
            : PrepareSelectionAsync(manager, interrupted.Sources.ToArray(), Output, null, decisions);
    }

    // Bind every reviewed file (including non-conflicts), both parents,
    // branch membership, and the exact choices that were available. No
    // user answer, authority or transfer ID is serialized in the reminder.
    private static string ReviewDigest(SelectionBatch batch, IReadOnlyList<string> alternatives, string? replaceSource) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1, batch.Files, batch.Branches, Alternatives = alternatives, ReplaceSource = replaceSource,
        })));

    private async Task<bool> ConfirmSelectionAsync(SelectionReview decisions, SelectionBatch batch,
        EngineConflictReview choice, string destination, CancellationToken ct)
    {
        if (decisions.Move is not null)
            return await decisions.Move(Array.AsReadOnly(batch.Files
                .Select(file => new EngineMoveItem(file.Source, file.Target, file.AcrossVolumes)).ToArray()));
        if (choice.Existing.Count == 0) return true;
        if (decisions.Conflict is null) throw ChangedSelection();
        var reminder = decisions.Interrupted;
        if (Browser is not null && reminder is null)
        {
            var tree = batch.Branches.Length != 0;
            string[] sources = tree ? [batch.Branches[0].Source] : batch.Files.Select(file => file.Source).ToArray();
            reminder = await Task.Run(() => BackgroundConflict.Begin(sources, destination, tree,
                ReviewDigest(batch, choice.Alternatives, choice.ReplaceSource)), ct);
        }
        ct.ThrowIfCancellationRequested();
        var accepted = await decisions.Conflict(choice);
        ct.ThrowIfCancellationRequested();
        if (reminder is not null) await Task.Run(reminder.Retire, ct);
        return accepted;
    }
}
