namespace SimpleFile.Core;

internal enum TransferReviewScope { All, Completed, Failed, Skipped, Pending, Kept, Metadata }

internal sealed record TransferPassInfo(int Committed, int Skipped, int Failed, int Pending, int Kept, int Metadata, bool CountOnly,
    long Children)
{
    internal string Summary
    {
        get
        {
            var parts = new List<string> { $"{Committed:N0} completed" };
            void Add(int n, string label) { if (n > 0) parts.Add($"{n:N0} {label}"); }
            Add(Failed, "failed");
            Add(Skipped, "skipped");
            Add(Pending, "pending");
            Add(Kept, "partial");
            Add(Metadata, "with omitted streams");
            if (!CountOnly && Children > 0)
                parts.Add(Children == 1 ? "1 change inside a merged folder" : $"{Children:N0} changes inside merged folders");
            return string.Join(" · ", parts);
        }
    }

    // The exported summary counts selected items. The review also lists
    // individual merge children, before their completed parent.
    internal long RowCount(TransferReviewScope scope) => CountOnly ? 0 : scope switch
    {
        TransferReviewScope.Completed => Committed + Children,
        TransferReviewScope.Skipped => Skipped,
        TransferReviewScope.Failed => Failed,
        TransferReviewScope.Pending => Pending,
        TransferReviewScope.Kept => Kept,
        TransferReviewScope.Metadata => Metadata,
        _ => Committed + Children + Skipped + Failed + Pending + Kept,
    };
}

internal sealed record TransferReviewPage(FileActionRow[] Rows, long Matches, long Offset)
{
    internal bool HasNext => Offset + Rows.Length < Matches;
}

// Search the same compressed, immutable pass snapshots the report exports.
// One request retains just a page, even when a merged folder contains millions
// of paths. Earlier passes describe attempts, including ones later retried.
internal sealed partial class TransferReview(bool move, byte[][] passes, TransferPassInfo[] counts)
{
    internal const int PageSize = 200;
    internal IReadOnlyList<TransferPassInfo> Counts { get; } = Array.AsReadOnly(counts);
    internal bool Move => move;

    internal Task<TransferReviewPage> FindAsync(TransferReviewScope scope = TransferReviewScope.All, string query = "",
        int pass = 0, long offset = 0, CancellationToken token = default)
    {
        if (pass < 0 || pass > passes.Length) throw new ArgumentOutOfRangeException(nameof(pass));
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        if (!Enum.IsDefined(scope)) throw new ArgumentOutOfRangeException(nameof(scope));
        return Task.Run(() =>
        {
            var page = new Search(scope, query.Trim(), offset, move);
            PassReader? reader = null;
            for (var i = 0; i < passes.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if ((pass == 0 || pass == i + 1) && page.BeginPass(Counts[i].RowCount(scope)))
                {
                    reader ??= new PassReader(page);
                    reader.Read(i + 1, passes[i], Counts[i].Children != 0, token);
                }
            }
            token.ThrowIfCancellationRequested();
            return page.Finish();
        }, token);
    }

    private sealed class Search(TransferReviewScope scope, string query, long offset, bool move)
    {
        private readonly List<FileActionRow> _rows = [];
        private long _matches, _total;
        internal TransferReviewPage Finish() => new(_rows.ToArray(), query.Length == 0 ? _total : _matches, offset);

        // With no search term the snapshot already knows the exact total.
        // Skip whole earlier passes and stop decompressing once the page fills.
        internal bool Full => query.Length == 0 && _rows.Count >= PageSize;

        internal bool BeginPass(long count)
        {
            if (count == 0) return false;
            if (query.Length != 0) return true;
            _total += count;
            if (_total <= offset) _matches = _total;
            return _total > offset && !Full;
        }

        internal bool Includes(TransferReviewScope group) => scope == TransferReviewScope.All || scope == group
            || scope == TransferReviewScope.Metadata && group == TransferReviewScope.Completed;

        internal bool MetadataOnly => scope == TransferReviewScope.Metadata;

        internal bool CountWithoutReading()
        {
            if (query.Length != 0 || _matches >= offset) return false;
            _matches++;
            return true;
        }

        internal void Visit(int pass, TransferReviewScope group, ReadOnlySpan<char> from, ReadOnlySpan<char> to,
            ReadOnlySpan<char> reason = default, ulong kept = 0, bool omitted = false, string? addition = null)
        {
            if (!Includes(group) || scope == TransferReviewScope.Metadata && !omitted) return;
            if (query.Length > 0 && !from.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !to.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !reason.Contains(query, StringComparison.OrdinalIgnoreCase)) return;
            if (_matches++ < offset || _rows.Count >= PageSize) return;
            var source = from.ToString();
            var destination = to.ToString();
            var completed = group == TransferReviewScope.Completed;
            var path = completed && destination.Length > 0 ? destination : source;
            var label = group switch
            {
                TransferReviewScope.Skipped => "Skipped",
                TransferReviewScope.Failed => "Failed",
                TransferReviewScope.Pending => "Pending",
                TransferReviewScope.Kept => "Partial",
                _ => addition ?? (move ? "Moved" : "Copied"),
            };
            var detail = completed ? (source.Length == 0 || source == path ? "" : $"From {source}")
                : destination.Length == 0 ? "" : $"To {destination}";
            if (omitted) detail = $"Alternate data streams were omitted. {detail}";
            if (!reason.IsWhiteSpace()) detail = $"{reason} {detail}";
            if (group == TransferReviewScope.Kept)
                detail = $"{EntryPresentation.FormatFileSize(kept)} kept for a possible retry. {detail}";
            if (group == TransferReviewScope.Pending) detail = "Not started in this pass.";
            _rows.Add(new(path.Length > 0 ? path : destination, $"Pass {pass:N0} · {label}", detail.Trim(), completed));
        }
    }
}
