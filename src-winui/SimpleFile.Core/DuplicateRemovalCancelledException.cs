namespace SimpleFile.Core;

/// <summary>The service has finished stopping and all successful removals have been accounted for.</summary>
internal sealed class DuplicateRemovalCancelledException(
    int completed, int requested, int undoable, string? failure, CancellationToken token)
    : OperationCanceledException("Duplicate cleanup stopped.", token)
{
    internal required IReadOnlyList<Ipc.PathOutcome> PathOutcomes { get; init; }
    public int Completed { get; } = completed;
    public int Requested { get; } = requested;
    public int Undoable { get; } = undoable;
    public string? Failure { get; } = failure;
}
