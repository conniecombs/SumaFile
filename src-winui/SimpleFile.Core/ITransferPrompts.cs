using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal enum SavedScanChoice { Cancel, ReadEverything, SkipFinished }
internal enum TransferRetryChoice { Cancel, Skip, Retry }

internal sealed record TransferConflictRequest(
    string Destination,
    IReadOnlyList<string> Conflicts,
    bool Move,
    string[] Sources,
    string? ExistingConflictPath = null,
    (int Index, int Count)? Position = null,
    bool AllowReplace = true,
    string? IncomingConflictPath = null,
    bool Links = false);

internal sealed record TransferConflictAnswer(string Action, bool ApplyToAll = false);

/// <summary>
/// A single operation's questions. The caller owns the decision history and retry plan.
/// The presenter owns the lifetime of the dialogs and honors cancellation while waiting or visible.
/// </summary>
internal interface ITransferPrompts
{
    Task<bool> AskAboutPreflightAsync(IReadOnlyList<string> lines, bool move, CancellationToken cancellationToken);
    Task<SavedScanChoice> AskAboutSavedScanAsync(SavedScans saved, int selected, CancellationToken cancellationToken);

    /// <summary>Returns null when the user stops the transfer.</summary>
    Task<TransferConflictAnswer?> ChooseConflictActionAsync(TransferConflictRequest request, CancellationToken cancellationToken);

    /// <summary>Only an affirmative response accepts the selected items. Declining skips these files.</summary>
    Task<bool> ReviewMetadataLossAsync(TransferMetadataReview review, bool move, CancellationToken cancellationToken);

    Task<TransferRetryChoice> PromptRetryFailedTransfersAsync(IReadOnlyList<TransferFailure> errors, bool move,
        int notStarted, IReadOnlyList<TransferKept> kept, CancellationToken cancellationToken);
}
