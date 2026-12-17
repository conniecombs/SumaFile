using System.Globalization;
using System.Text;

namespace SimpleFile.Core;

public sealed record WorkflowContext(string Folder, string? Other, IReadOnlyList<string> Selected, DateTimeOffset? Now = null,
    AnnotationIndex? Annotations = null, IReadOnlyDictionary<string, SimpleFile.Ipc.Tag[]>? FileTags = null);

internal sealed class WorkflowTemplate
{
    internal static string[] Arguments(string template) =>
        template.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private readonly IReadOnlyList<FileTemplate.Part> _parts;
    internal bool NeedsItem { get; private set; }
    internal bool NeedsMetadata { get; private set; }
    internal bool NeedsDigest { get; private set; }

    internal static void Validate(string template) => _ = new WorkflowTemplate(template);

    // Compile once per step and scan only the authored text. The value of a
    // placeholder, including an apparently valid expression, is never reparsed.
    internal WorkflowTemplate(string template)
    {
        _parts = FileTemplate.Parse(template, ValidateToken);
        if (_parts.Any(part => part.Formula is not null)) NeedsItem = NeedsMetadata = true;
    }

    private void ValidateToken(string token)
    {
        switch (token)
        {
            case "folder": case "other": case "date": case "year": case "month": break;
            case "path": case "name": case "stem": case "parent": case "suffix": case "ext": case "index":
                NeedsItem = true; break;
            case "modified": case "created": case "bytes": case "rating": case "note": NeedsItem = NeedsMetadata = true; break;
            case "sha256": NeedsItem = NeedsDigest = true; break;
            default: throw new InvalidDataException($"Unknown placeholder {{{token}}}. Use {{paths}} only on its own program argument line.");
        }
    }

    public string Expand(string folder, string? other, FileVariables item, string? hash)
    {
        var result = new StringBuilder();
        foreach (var part in _parts)
        {
            result.Append(part.Literal ? part.Text : part.Formula?.Format(item) ?? part.Text switch
            {
                "folder" => folder,
                "other" => !string.IsNullOrEmpty(other) ? other : throw new InvalidDataException("Open the second local pane to use {other}."),
                "path" => item.Path,
                "name" => item.Name,
                "parent" => Path.GetDirectoryName(item.Path) ?? folder,
                "stem" => Path.GetFileNameWithoutExtension(item.Path),
                "suffix" => Path.GetExtension(item.Path),
                "ext" => Path.GetExtension(item.Path).TrimStart('.') is { Length: > 0 } ext ? ext.ToLowerInvariant() : "No extension",
                "index" => item.Index.ToString("D3", CultureInfo.InvariantCulture),
                "date" => item.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                "year" => item.Now.ToString("yyyy", CultureInfo.InvariantCulture),
                "month" => item.Now.ToString("MM", CultureInfo.InvariantCulture),
                "modified" or "created" => item.Date(part.Text)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    ?? throw new InvalidDataException($"Date unavailable for {item.Name}."),
                "rating" => (item.Annotation?.Rating ?? 0).ToString(CultureInfo.InvariantCulture),
                "note" => item.Annotation?.Note ?? "",
                "bytes" => item.Bytes.ToString(CultureInfo.InvariantCulture),
                "sha256" => hash ?? throw new InvalidDataException("SHA-256 requires an ordinary file."),
                _ => throw new InvalidDataException("Unrecognized template."),
            });
            if (result.Length > 32767) throw new InvalidDataException("Expanded text is too long.");
        }
        return result.ToString();
    }
}
