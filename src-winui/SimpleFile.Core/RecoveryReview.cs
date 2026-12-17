using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>A selection is a whole job. Searching and paging affect only what is shown.</summary>
internal sealed class RecoveryReview
{
    private readonly InterruptedTransferContinuation _plan;
    public bool Discard { get; }
    public int Count => Discard ? _plan.Kept.Length : _plan.Items.Length;
    public string Destination => _plan.Destination;

    public RecoveryReview(InterruptedTransferContinuation plan, bool discard)
    {
        _plan = plan;
        Discard = discard;
    }

    public string Label(int number)
    {
        var action = _plan.Move ? "Move" : "Copy";
        var total = Count == 1 ? "1 item" : $"{Count:N0} items";
        var kept = _plan.Kept.Aggregate(0UL, (sum, file) => sum + Math.Min(ulong.MaxValue - sum, file.Bytes));
        var bytes = _plan.Kept.Length == 0 ? "" : $"  ·  {TransferProgressFormatter.FormatBytes(kept)} kept";
        return $"{number}.  {action}  ·  {total}{bytes}  ·  {Destination}";
    }

    public string Consequence => Discard
        ? "Only the saved partial copies for this job will be removed. This cannot be undone. The original files stay in place."
        : _plan.Move
            ? "This move will remove each source after transfer. Conflicts will be checked again."
            : "This copy keeps the originals. Conflicts will be checked again.";

    public RecoveryPath At(int index)
    {
        if (Discard)
        {
            var file = _plan.Kept[index];
            return new(file.Source, file.Destination, file.Bytes);
        }
        var item = _plan.Items[index];
        return new(item.Source, item.Destination, null);
    }

    public int[] Filter(string query, CancellationToken token = default)
    {
        query = query.Trim();
        var matches = new List<int>();
        for (var i = 0; i < Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = At(i);
            if (query.Length == 0 || row.Source.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                row.Destination.Contains(query, StringComparison.OrdinalIgnoreCase)) matches.Add(i);
        }
        return matches.ToArray();
    }

    /// <summary>Remove only the selected offer. Two identical jobs can be independent.</summary>
    internal static IReadOnlyList<InterruptedTransferContinuation> Remaining(
        IReadOnlyList<InterruptedTransferContinuation> all, InterruptedTransferContinuation selected, bool discard)
    {
        var result = all.ToList();
        var index = result.FindIndex(item => ReferenceEquals(item, selected));
        if (index < 0) throw new InvalidOperationException("The selected job is no longer available.");
        if (discard && !selected.Ended) result[index] = selected with { Kept = [] };
        else result.RemoveAt(index);
        return result;
    }
}

internal readonly record struct RecoveryPath(string Source, string Destination, ulong? Bytes);
