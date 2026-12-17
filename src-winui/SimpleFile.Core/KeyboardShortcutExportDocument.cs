using System.Text.Json;

namespace SimpleFile.Core;

public sealed partial class KeyboardShortcutExportDocument
{
    public const int MaxLength = 1024 * 1024;

    // Settings saved by earlier versions may still use one string per command. Imported files go through
    // a stricter path than the tolerant startup reader so a malformed file cannot reset the whole editor.
    private static Dictionary<string, List<string>> ReadFile(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaxLength)
            throw new InvalidDataException("Choose a nonempty SumaFile shortcuts file up to 1 MB.");
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 6 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw InvalidFile();
            if (root.TryGetProperty("format", out _) || root.TryGetProperty("version", out _) || root.TryGetProperty("overrides", out _))
            {
                var names = new HashSet<string>(StringComparer.Ordinal);
                if (root.EnumerateObject().Any(property => !names.Add(property.Name))
                    || !root.TryGetProperty("format", out var format) || !format.ValueEquals(CurrentFormat)
                    || !root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var number)
                    || number != CurrentVersion || !root.TryGetProperty("overrides", out var values)
                    || values.ValueKind != JsonValueKind.Object)
                    throw InvalidFile();
                root = values;
            }

            var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                var command = KeyboardShortcutMap.Find(property.Name);
                if (command is not { IsEditable: true })
                    throw new InvalidDataException("This file refers to an unknown or fixed command. Check its SumaFile version.");
                if (result.ContainsKey(command.Id))
                    throw new InvalidDataException($"The file lists {command.Label} more than once.");
                var text = property.Value;
                List<string> keys = text.ValueKind switch
                {
                    JsonValueKind.String => KeyboardShortcutMap.SplitShortcutText(text.GetString()),
                    JsonValueKind.Array => text.EnumerateArray().Select(item => item.GetString() ?? "").ToList(),
                    _ => throw InvalidFile(),
                };
                if (keys.Count > 64 || keys.Count == 0 && text.ValueKind == JsonValueKind.String && text.GetString() != "")
                    throw InvalidFile();
                foreach (var key in keys)
                {
                    if (key.Length > 128 || !KeyboardShortcutMap.TryParseShortcut(key, out var gesture, out _)
                        || gesture is null || KeyboardShortcutMap.FixedBinding(gesture) is not null)
                        throw new InvalidDataException($"Check the shortcut for {command.Label}. Its key is invalid or reserved.");
                }
                result.Add(command.Id, keys);
            }
            return KeyboardShortcutMap.NormalizeOverrides(result);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            throw InvalidFile();
        }
    }

    private static InvalidDataException InvalidFile() =>
        new("This file is damaged or uses an unsupported shortcut format. Your shortcuts are unchanged.");
}
