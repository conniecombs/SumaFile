using System.Text.Json;

namespace SimpleFile.Core;

public static class RenamePreviewReport
{
    public static Task<string> WriteAsync(string directory, IReadOnlyList<AdvancedRenamePreviewRow> rows,
        CancellationToken token = default) =>
        Task.Run(() => NewReport.Write(directory, "Rename preview", ".json", stream =>
        {
            using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
            json.WriteStartObject();
            json.WriteString("format", "sumafile.rename-preview.v1");
            json.WriteString("reviewedUtc", DateTimeOffset.UtcNow);
            json.WriteNumber("count", rows.Count);
            json.WriteStartArray("items");
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                json.WriteStartObject();
                json.WriteString("path", row.Path);
                json.WriteString("proposedName", row.NewName);
                json.WriteBoolean("changed", row.Changed);
                json.WriteBoolean("numberedConflict", row.ConflictNumbered);
                if (row.Error is not null) json.WriteString("problem", row.Error);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
            json.Flush();
        }, token), token);
}
