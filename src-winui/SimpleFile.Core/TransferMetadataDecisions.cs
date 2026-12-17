using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>Consent belongs to this job and these exact files. A retry may also need a conflict decision.</summary>
public sealed class TransferMetadataDecisions(bool move)
{
    private readonly HashSet<(string Source, string Destination)> _approved = [];
    private readonly HashSet<MetadataTarget> _omitted = [];

    internal static async Task<TransferItemRequest[]> ReviewAsync(ITransferPrompts prompts,
        IReadOnlyList<TransferFailure> files, bool move, CancellationToken cancellationToken,
        Action<CancellationToken>? requireCurrent = null)
    {
        var review = await Task.Run(() => new TransferMetadataReview(files), cancellationToken);
        requireCurrent?.Invoke(cancellationToken);
        var confirmed = await prompts.ReviewMetadataLossAsync(review, move, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return confirmed ? await Task.Run(review.ApprovedItems, cancellationToken) : [];
    }

    public void Apply(IReadOnlyList<TransferItemRequest> chosen, IReadOnlyList<TransferItemRequest> next)
    {
        foreach (var item in chosen)
        {
            if (item.AllowStreamLoss)
                _approved.Add((item.Source, item.Destination));
        }
        foreach (var item in next)
            item.AllowStreamLoss = _approved.Contains((item.Source, item.Destination));
    }

    public void Record(IEnumerable<TransferResult> committed)
    {
        foreach (var item in committed)
            if (item.StreamsOmitted)
                _omitted.Add(new(item.Source, item.Destination));
    }

    public string Summary =>
        $"{_omitted.Count:N0} {(_omitted.Count == 1 ? "item was" : "items were")} {(move ? "moved" : "copied")} without some Windows metadata.";

    public string? Warning => _omitted.Count == 0 ? null
        : Summary + Environment.NewLine + string.Join(Environment.NewLine,
            _omitted.Take(12).Select(item => $"{item.Source} → {item.Destination}"))
            + (_omitted.Count > 12 ? Environment.NewLine + $"And {_omitted.Count - 12:N0} more. See the transfer report for details." : "");
}

public sealed record MetadataTarget(string Source, string Destination);

/// <summary>File and folder exceptions require an affirmative choice per source and destination pair.</summary>
public sealed class TransferMetadataReview
{
    private readonly MetadataTarget[] _items;
    private readonly HashSet<int> _approved = [];
    public TransferMetadataReview(IEnumerable<TransferFailure> failures)
    {
        _items = failures.Where(failure => failure.Kind == "streams_unsupported"
                && !string.IsNullOrWhiteSpace(failure.Source) && !string.IsNullOrWhiteSpace(failure.Destination))
            .Select(failure => new MetadataTarget(failure.Source, failure.Destination)).Distinct().ToArray();
    }

    public int Count => _items.Length;
    public int Selected => _approved.Count;
    public MetadataTarget At(int index) => _items[index];
    public bool Includes(int index) => _approved.Contains(index);

    public void Set(int index, bool selected)
    {
        if ((uint)index >= (uint)_items.Length) throw new ArgumentOutOfRangeException(nameof(index));
        if (selected) _approved.Add(index);
        else _approved.Remove(index);
    }

    public void Clear() => _approved.Clear();

    public int[] Matches(string filter, CancellationToken token)
    {
        var text = filter.Trim();
        var result = new List<int>();
        for (int i = 0; i < _items.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var item = _items[i];
            if (text.Length == 0 || item.Source.Contains(text, StringComparison.OrdinalIgnoreCase)
                || item.Destination.Contains(text, StringComparison.OrdinalIgnoreCase)) result.Add(i);
        }
        return [.. result];
    }

    public TransferItemRequest[] ApprovedItems() => _approved.Order().Select(index => new TransferItemRequest
    {
        Source = _items[index].Source,
        Destination = _items[index].Destination,
        AllowStreamLoss = true,
        Action = "error",
    }).ToArray();
}
