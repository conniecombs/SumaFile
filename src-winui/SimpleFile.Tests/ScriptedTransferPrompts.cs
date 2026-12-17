using SimpleFile.Core;
using SimpleFile.Ipc;

namespace SimpleFile.Tests;

/// <summary>Each test supplies only the answers its transfer should ask for. An unexpected question fails the run.</summary>
internal sealed class ScriptedTransferPrompts : ITransferPrompts
{
    public List<string> Calls { get; } = [];
    public List<TransferConflictRequest> Conflicts { get; } = [];

    public Func<TransferConflictRequest, CancellationToken, Task<TransferConflictAnswer?>>? Conflict { get; set; }
    public Func<IReadOnlyList<string>, bool, bool>? Preflight { get; set; }
    public Func<SavedScans, int, SavedScanChoice>? SavedScan { get; set; }
    public Func<IReadOnlyList<TransferFailure>, bool, int, IReadOnlyList<TransferKept>, TransferRetryChoice>? Retry { get; set; }
    public Func<TransferMetadataReview, bool, bool>? Metadata { get; set; }

    public Task<TransferConflictAnswer?> ChooseConflictActionAsync(TransferConflictRequest request,
        CancellationToken cancellationToken)
    {
        Calls.Add("conflict");
        Conflicts.Add(request);
        return Conflict?.Invoke(request, cancellationToken) ?? throw new InvalidOperationException("Unexpected conflict.");
    }

    public Task<bool> AskAboutPreflightAsync(IReadOnlyList<string> lines, bool move, CancellationToken cancellationToken)
    {
        Calls.Add("preflight");
        return Task.FromResult(Preflight?.Invoke(lines, move) ?? throw new InvalidOperationException("Unexpected preflight."));
    }

    public Task<SavedScanChoice> AskAboutSavedScanAsync(SavedScans saved, int selected, CancellationToken cancellationToken)
    {
        Calls.Add("saved scan");
        return Task.FromResult(SavedScan?.Invoke(saved, selected) ?? throw new InvalidOperationException("Unexpected saved scan."));
    }

    public Task<TransferRetryChoice> PromptRetryFailedTransfersAsync(IReadOnlyList<TransferFailure> errors,
        bool move, int notStarted, IReadOnlyList<TransferKept> kept, CancellationToken cancellationToken)
    {
        Calls.Add("retry");
        return Task.FromResult(Retry?.Invoke(errors, move, notStarted, kept) ?? throw new InvalidOperationException("Unexpected retry."));
    }

    public Task<bool> ReviewMetadataLossAsync(TransferMetadataReview review, bool move, CancellationToken cancellationToken)
    {
        Calls.Add("metadata");
        return Task.FromResult(Metadata?.Invoke(review, move) ?? throw new InvalidOperationException("Unexpected metadata loss."));
    }
}
