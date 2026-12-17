namespace SimpleFile.Core;

/// <summary>
/// Deleting several items for good stopped at one that failed. <see cref="Deleted"/> items before it are gone;
/// the message is that of the failure.
/// </summary>
public sealed class DeleteStoppedException(int deleted, Exception inner) : Exception(inner.Message, inner)
{
    public int Deleted { get; } = deleted;
    internal IReadOnlyList<Ipc.PathOutcome>? PathOutcomes { get; init; }
}
