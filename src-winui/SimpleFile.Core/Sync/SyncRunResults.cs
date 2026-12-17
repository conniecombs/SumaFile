using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

/// <summary>Exact counts. An interrupted action might have written a file even if no outcome was received.</summary>
internal sealed record SyncResultTotals(long Planned, long Completed, long Failed, long Skipped, long Protected,
    long Unconfirmed, long AssumedMatches, long Bytes, long Versioned, long Recycled, long Permanent)
{
    [JsonIgnore]
    internal string Summary
    {
        get
        {
            var counts = new List<string> { $"{Completed:N0} done" };
            void Add(long n, string label) { if (n > 0) counts.Add($"{n:N0} {label}"); }
            Add(Failed, "failed");
            Add(Skipped, "skipped");
            Add(Protected, "protected");
            Add(Unconfirmed, "unconfirmed");
            Add(AssumedMatches, "assumed matches");
            return string.Join(" · ", counts);
        }
    }

    [JsonIgnore]
    internal string Recovery => string.Join(" · ", new[]
    {
        Versioned > 0 ? $"{Versioned:N0} kept in versions" : null,
        Recycled > 0 ? $"{Recycled:N0} recycled" : null,
        Permanent > 0 ? $"{Permanent:N0} permanently removed" : null,
    }.Where(s => s is not null));
}

// A terminal queue row keeps this in memory. The only way to persist the
// per-item contents is for the user to save an explicit results report.
internal sealed class SyncRunResults
{
    private readonly string _resolvedLeft, _resolvedRight;
    internal string Name { get; }
    internal string Left { get; }
    internal string Right { get; }
    internal SyncMode Mode { get; }
    internal string Comparison { get; }
    internal int? SelectedCount { get; }
    internal string Run { get; }
    internal DateTimeOffset StartedUtc { get; }
    internal DateTimeOffset FinishedUtc { get; }
    internal SyncRunStatus Status { get; }
    internal string? Error { get; }
    internal SyncResultTotals Totals { get; }
    internal IReadOnlyList<SyncResultItem> Items { get; }
    internal long Omitted => Totals.Completed + Totals.Failed + Totals.Skipped + Totals.Protected - Items.Count;

    internal SyncRunResults(SyncPair pair, string resolvedLeft, string resolvedRight, string run, DateTimeOffset start,
        SyncRunStatus status, string? error, SyncResultTotals totals, IEnumerable<SyncResultItem> items)
    {
        _resolvedLeft = resolvedLeft;
        _resolvedRight = resolvedRight;
        Name = pair.Name;
        Left = pair.Left;
        Right = pair.Right;
        Mode = pair.Mode;
        Comparison = pair.CompareContents ? "SHA-256" : pair.SizeOnly ? "size" : "size and date";
        SelectedCount = pair.Selection?.Count;
        Run = run;
        StartedUtc = start;
        FinishedUtc = DateTimeOffset.UtcNow;
        Status = status;
        Error = error;
        Totals = totals;
        Items = Array.AsReadOnly(items.ToArray());
    }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter<SyncItemOutcome>(), new JsonStringEnumConverter<SyncPreviousItem>(),
            new JsonStringEnumConverter<SyncAction>() },
    };

    internal Task<string> ExportAsync(string directory, CancellationToken token = default) => Task.Run(() =>
    {
        var folder = SyncPaths.ReportFolder(directory, Left, Right, _resolvedLeft, _resolvedRight);
        return NewReport.Write(folder, "SumaFile sync results", ".json", stream =>
        {
            using var json = new Utf8JsonWriter(stream, new() { Indented = true });
            json.WriteStartObject();
            json.WriteString("format", "sumafile.sync-results.v1");
            json.WriteString("exportedUtc", DateTimeOffset.UtcNow);
            json.WriteString("run", Run);
            json.WriteString("name", Name);
            json.WriteString("left", Left);
            json.WriteString("right", Right);
            json.WriteString("direction", Mode.ToString());
            json.WriteString("comparison", Comparison);
            if (SelectedCount is int selected) json.WriteNumber("selectionCount", selected);
            json.WriteString("startedUtc", StartedUtc);
            json.WriteString("finishedUtc", FinishedUtc);
            json.WriteString("status", Status.ToString());
            if (Error is not null) json.WriteString("error", Error);
            json.WritePropertyName("summary");
            JsonSerializer.Serialize(json, Totals, Options);
            json.WriteNumber("omittedItems", Omitted);
            json.WriteStartArray("items");
            foreach (var item in Items)
            {
                token.ThrowIfCancellationRequested();
                JsonSerializer.Serialize(json, item, Options);
                if (json.BytesPending >= 128 * 1024) json.Flush();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }, token);
    }, token);
}
