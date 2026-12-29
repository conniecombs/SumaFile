using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

// Read the engine's immutable changes while the engine is stopped. The
// compact representation in retention.rs still has the original checksum.
internal static class StoredCopyChange
{
    private static readonly JsonSerializerOptions Strict = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4,
        RespectNullableAnnotations = true,
    };

    internal static LocalCopyChange Read(long sequence, string operation, string digest, string body,
        string checksum, out bool compact)
    {
        if (!Guid.TryParseExact(operation, "N", out var id) || id == Guid.Empty || operation != id.ToString("N")
            || digest.Length != 64 || !digest.All(char.IsAsciiHexDigitLower))
            throw new InvalidDataException("Invalid transfer event identity.");

        using var json = JsonDocument.Parse(body, new() { MaxDepth = 4, AllowDuplicateProperties = false });
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Expected a transfer event.");
        compact = root.TryGetProperty("retained", out var retained);
        if (compact) body = Expand(sequence, operation, digest, root, retained, body);
        if (LocalCopyPilot.Checksum(body) != checksum || JsonSerializer.Deserialize<LocalCopyChange>(body, Strict)
            is not { } change || change.Sequence != sequence || change.OperationId != operation)
            throw new InvalidDataException("Transfer event changed.");

        if (change.Receipt is { } receipt)
        {
            if (receipt.IntentDigest != digest || receipt.Status != change.State || LocalCopyReplay.Phase(change.State) != 2)
                throw new InvalidDataException("Transfer outcome changed.");
            LocalCopyPilot.ValidateReceiptShape(id, receipt);
        }
        else if (LocalCopyReplay.Phase(change.State) == 2)
            throw new InvalidDataException("Missing transfer receipt.");
        return change;
    }

    // Retain the engine's original UTF-8 JSON string tokens, including non-BMP
    // filenames. Re-serializing with a different escaping policy breaks the hash.
    private static string Expand(long sequence, string id, string digest, JsonElement root, JsonElement retained, string body)
    {
        if (root.GetPropertyCount() != 2 || !root.TryGetProperty("state", out var state)
            || state.ValueKind != JsonValueKind.String || state.GetString() is not ("completed" or "failed")
            || retained.ValueKind != JsonValueKind.Object || retained.GetPropertyCount() != 5)
            throw new InvalidDataException("Invalid compact transfer event.");
        var status = state.GetString()!;
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in new[] { "source", "destination", "source_revision", "revision", "reason" })
        {
            if (!retained.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String
                && !(key == "revision" && value.ValueKind == JsonValueKind.Null))
                throw new InvalidDataException("Invalid retained receipt field.");
            tokens.Add(key, value.GetRawText());
        }
        var bytes = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(bytes);
        void Field(string name, string key)
        {
            writer.WritePropertyName(name);
            writer.WriteRawValue(tokens[key]);
        }

        // The engine only reads the exact compact format that it wrote.
        writer.WriteStartObject();
        writer.WriteString("state", status);
        writer.WriteStartObject("retained");
        foreach (var key in tokens.Keys) Field(key, key);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        if (Encoding.UTF8.GetString(bytes.WrittenSpan) != body)
            throw new InvalidDataException("Noncanonical compact receipt.");

        bytes.Clear();
        writer.Reset(bytes);
        writer.WriteStartObject();
        writer.WriteNumber("sequence", sequence);
        writer.WriteString("operationId", id);
        writer.WriteString("state", status);
        writer.WriteStartObject("receipt");
        writer.WriteString("operationId", id);
        writer.WriteString("attemptId", id + "-1");
        writer.WriteString("receiptId", id + "-1-terminal");
        writer.WriteString("intentDigest", digest);
        writer.WriteNumber("sequence", 2);
        Field("sourceRevision", "source_revision");
        var reason = retained.GetProperty("reason").GetString();
        writer.WriteBoolean("undoEligible", status == "completed" && reason is "published" or "moved" or "verifiedMove");
        Field("reason", "reason");
        writer.WriteString("status", status);
        Field("source", "source");
        Field("destination", "destination");
        Field("revision", "revision");
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(bytes.WrittenSpan);
    }
}
