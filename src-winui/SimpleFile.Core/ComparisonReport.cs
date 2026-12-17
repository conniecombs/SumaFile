using System.Text.Json;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>Record the reviewed metadata and its limits. Saving does not re-read the source files.</summary>
internal static class ComparisonReport
{
    internal const long Limit = 256L * 1024 * 1024;

    internal static Task<string> ExportAsync(string directory, string destination, TransferComparison comparison,
        CancellationToken token = default, long maximumBytes = Limit) => Task.Run(() =>
    {
        var folder = SyncPaths.Root(directory);
        void CheckLocation(string path)
        {
            if (path.Length > 0 && PathRules.PathContains(path, folder))
                throw new IOException("Save the report outside the compared items and destination folder.");
        }

        CheckLocation(destination);
        foreach (var item in comparison.Items)
        {
            token.ThrowIfCancellationRequested();
            CheckLocation(item.Source);
            CheckLocation(item.Destination);
        }

        return NewReport.Write(folder, "SumaFile comparison", ".json", stream =>
        {
            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            void CheckSize()
            {
                if (json.BytesCommitted + json.BytesPending > maximumBytes)
                    throw new InvalidDataException("The comparison report is too large. Compare fewer items at once.");
                if (json.BytesPending >= 128 * 1024) json.Flush();
            }

            json.WriteStartObject();
            json.WriteString("format", "sumafile.comparison.v1");
            json.WriteString("exportedUtc", DateTimeOffset.UtcNow);
            json.WriteString("destination", destination);
            json.WriteString("rule", TransferComparisonText.Rule);
            json.WriteBoolean("comparedContents", false);
            json.WriteString("coverage", "Up to 100 example paths per class. Destination-only folders are counted without reading their contents.");
            json.WriteBoolean("readErrors", comparison.Total.Unreadable.Folders > 0);
            json.WriteNumber("files", comparison.Files);
            json.WriteNumber("folders", comparison.Folders);
            if (comparison.FreeBytes is { } free) json.WriteNumber("freeBytes", free);
            if (comparison.AllocationUnit is { } unit) json.WriteNumber("allocationUnit", unit);
            json.WriteNumber("estimatedMissingSpace", TransferSpace.Compare(comparison, false).Space);
            json.WriteNumber("estimatedMissingAndDifferentSpace", TransferSpace.Compare(comparison, true).Space);
            json.WritePropertyName("total");
            JsonSerializer.Serialize(json, comparison.Total);
            CheckSize();
            json.WriteStartArray("items");
            foreach (var item in comparison.Items)
            {
                token.ThrowIfCancellationRequested();
                JsonSerializer.Serialize(json, item);
                CheckSize();
            }
            json.WriteEndArray();
            json.WriteEndObject();
            CheckSize();
        }, token);
    }, token);
}
