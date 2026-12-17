using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

/// <summary>A portable recipe, with no local ID, shortcut, event binding or prior approval.</summary>
public static class WorkflowScript
{
    public const int MaximumBytes = 512 * 1024;
    private const string Format = "sumafile.workflow.v1";
    private sealed record Script(string Format, string Name, WorkflowInput Input, string Include,
        string Exclude, WorkflowStep[] Steps);

    // This is plain JSON edited as text, never embedded in HTML. Preserve the
    // actual operators and accented names instead of displaying escape codes.
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        MaxDepth = 8,
        AllowDuplicateProperties = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string FormatText(Workflow definition)
    {
        var saved = definition.Checked();
        var text = JsonSerializer.Serialize(new Script(Format, saved.Name, saved.Input, saved.Pattern, saved.Exclude, saved.Steps), Options);
        CheckLength(text);
        return text;
    }

    private static void CheckLength(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > MaximumBytes)
            throw new InvalidDataException("Choose a non-empty workflow script up to 512 KiB.");
    }

    public static Workflow Parse(string text)
    {
        CheckLength(text);
        try
        {
            var script = JsonSerializer.Deserialize<Script>(text, Options);
            if (script is not { Format: Format }) throw new InvalidDataException("Expected a sumafile.workflow.v1 script.");
            return new Workflow
            {
                Name = script.Name, Input = script.Input, Pattern = script.Include,
                Exclude = script.Exclude, Steps = script.Steps,
            }.Checked();
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Check line {e.LineNumber + 1}, byte {e.BytePositionInLine + 1}. {e.Message}", e);
        }
    }

    public static string Read(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = FileRevision.OpenOrdinaryFile(path);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("Choose a workflow script up to 512 KiB.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        token.ThrowIfCancellationRequested();
        return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
    }

    public static string Export(string folder, Workflow workflow, CancellationToken token)
    {
        var data = Encoding.UTF8.GetBytes(FormatText(workflow));
        return NewReport.Write(folder, "SumaFile workflow", ".sfworkflow.json", stream => stream.Write(data), token);
    }
}
