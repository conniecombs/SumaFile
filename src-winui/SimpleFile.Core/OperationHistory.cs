namespace SimpleFile.Core;

public sealed record OperationHistoryItem(OperationRecord Record, OperationJournalEntry? Detail, bool Session)
{
    public bool Retryable => Session && Record.Kind is "copy" or "move" && Record.Status is "failed" or "cancelled"
        && Record.Sources.Length > 0 && !string.IsNullOrWhiteSpace(Record.Destination);

    public SyncPair? VersionsPair =>
        Detail?.Sync is { Run.Length: > 0 } sync && sync.PairId != Guid.Empty
            && (sync.Versioned > 0 || Record.Status is "started" or "failed" or "cancelled")
            && Record.Kind.StartsWith("Sync ", StringComparison.Ordinal)
            && Record.Sources is [var source] && !string.IsNullOrWhiteSpace(Record.Destination)
            ? new() { Name = Record.Kind[5..], Id = sync.PairId, Left = source, Right = Record.Destination }
            : null;

    public string Status => Record.Status switch
    {
        "started" => "No completion recorded",
        "failed" => "Failed",
        "cancelled" => "Cancelled",
        "completed" => "Completed",
        "skipped" => "Skipped",
        _ => Record.Status,
    };

    public string Title => $"{Record.At.LocalDateTime:g}  ·  {Record.Kind}  ·  {Status}";

    public string Summary
    {
        get
        {
            var details = new List<string> { Status };
            if (Detail?.Files is { } files)
            {
                var unit = Detail.Sync is null ? "file" : "action";
                details.Add($"{files:N0} {unit}{(files == 1 ? "" : "s")}");
            }
            if (Detail?.Sync is { } sync)
            {
                if (sync.Versioned > 0) details.Add($"{sync.Versioned:N0} in .sumafile-versions");
                if (sync.Recycled > 0) details.Add($"{sync.Recycled:N0} in the Recycle Bin");
                if (sync.Permanent > 0) details.Add($"{sync.Permanent:N0} removed permanently");
            }
            if (Detail?.Bytes is { } bytes) details.Add(EntryPresentation.FormatFileSize(bytes));
            if (Detail?.DurationMs is { } ms) details.Add(ms < 1000 ? $"{ms} ms" : $"{ms / 1000d:N1} s");
            if (Detail?.Skipped > 0) details.Add($"{Detail.Skipped:N0} skipped");
            if (Detail?.FailureCount > 0) details.Add($"{Detail.FailureCount:N0} failures");
            return string.Join("  ·  ", details);
        }
    }

    public string Problems => string.Join("\n", new[] { Detail?.Error }
        .Concat(Detail?.Failures?.Select(f => $"{f.Source} → {f.Destination}   {f.Error}") ?? [])
        .Where(message => !string.IsNullOrWhiteSpace(message)));

    internal bool Matches(string term) =>
        Title.Contains(term, StringComparison.CurrentCultureIgnoreCase)
        || Summary.Contains(term, StringComparison.CurrentCultureIgnoreCase)
        || Record.Description.Contains(term, StringComparison.OrdinalIgnoreCase)
        || Record.Destination.Contains(term, StringComparison.OrdinalIgnoreCase)
        || Record.Sources.Any(path => path.Contains(term, StringComparison.OrdinalIgnoreCase))
        || Problems.Contains(term, StringComparison.OrdinalIgnoreCase);
}

public static class OperationHistory
{
    public static IReadOnlyList<OperationHistoryItem> Load(OperationJournal? journal, IReadOnlyList<OperationRecord> session)
    {
        var rows = session.Select(r => new OperationHistoryItem(r, null, true)).ToList();
        if (journal is null) return rows;
        var open = new Dictionary<string, OperationJournalEntry>();
        var entries = new OperationJournal(journal.Path + ".1").ReadEntries().Concat(journal.ReadEntries());
        foreach (var line in entries)
        {
            if (string.IsNullOrWhiteSpace(line.OperationId) || string.IsNullOrWhiteSpace(line.OperationType)
                || string.IsNullOrWhiteSpace(line.State)) continue;
            if (line.State == "started") { open[line.OperationId] = line; continue; }
            open.Remove(line.OperationId, out var start);
            Add(start ?? line, line);
        }
        foreach (var start in open.Values) Add(start, start);
        return rows.OrderByDescending(row => row.Record.At).ToArray();

        void Add(OperationJournalEntry start, OperationJournalEntry end)
        {
            var record = new OperationRecord
            {
                Id = start.OperationId, Kind = start.OperationType, Status = end.State, At = end.Timestamp,
                Sources = start.Sources?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray() ?? [],
                Destination = start.Destination ?? "", Move = start.OperationType == "move",
            };
            // A current session row carries the retry context. Attach the
            // actual pass details to it instead of showing the same job twice.
            var match = rows.FindIndex(0, session.Count, item => item.Detail is null && item.Record.Kind == record.Kind
                && item.Record.Status == record.Status && Math.Abs((item.Record.At - record.At).TotalSeconds) < 5
                && PathRules.PathsEqual(item.Record.Destination, record.Destination)
                && item.Record.Sources.SequenceEqual(record.Sources, PathRules.PathComparer));
            if (match >= 0) rows[match] = rows[match] with { Detail = end };
            else rows.Add(new(record, end, false));
        }
    }

    public static IReadOnlyList<OperationHistoryItem> Filter(IReadOnlyList<OperationHistoryItem> rows, string search,
        string? state, CancellationToken token = default)
    {
        var terms = search.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0 && state is null) return rows;
        var matches = new List<OperationHistoryItem>();
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            if (state == "session" ? !row.Session : state is not null && row.Record.Status != state) continue;
            if (terms.All(row.Matches)) matches.Add(row);
        }
        return matches;
    }
}
