using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

/// <summary>Ordered references, never copies. Path identity keeps the case returned by case-sensitive folders.</summary>
public sealed record FileCollection(Guid Id, Guid Revision, string Name, string[] Paths)
{
    public const int MaximumItems = SearchViewModel.FlatViewLimit;
    private const int MaximumBytes = 28 * 1024 * 1024;
    private const string Format = "sumafile.collection.v1";
    private sealed record Portable(string Format, string Name, string[] Paths);
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 6,
    };

    public static FileCollection Create(string name, IEnumerable<string> paths) =>
        new(Guid.NewGuid(), Guid.Empty, CheckedName(name), Normalize(paths));

    public FileCollection Add(IEnumerable<string> paths) => this with { Paths = Normalize(Paths.Concat(paths)) };

    public FileCollection Remove(IEnumerable<string> paths)
    {
        var remove = paths.Select(OrdinaryPath).ToHashSet(StringComparer.Ordinal);
        return this with { Paths = Paths.Where(path => !remove.Contains(path)).ToArray() };
    }

    internal FileCollection Checked()
    {
        if (Id == Guid.Empty || Paths is null) throw new InvalidDataException("The collection is missing its ID or paths.");
        return this with { Name = CheckedName(Name), Paths = Normalize(Paths) };
    }

    private static string CheckedName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 96 || name.Any(char.IsControl))
            throw new InvalidDataException("Give the collection a name of up to 96 characters.");
        return name.Trim();
    }

    private static string[] Normalize(IEnumerable<string> paths)
    {
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<string>();
        long length = 0;
        foreach (var input in paths)
        {
            var path = OrdinaryPath(input);
            if (!distinct.Add(path)) continue;
            length += path.Length;
            if (ordered.Count >= MaximumItems || length > MaximumBytes)
                throw new InvalidDataException("Use up to 250,000 paths and 28 MiB per collection.");
            ordered.Add(path);
        }
        return [.. ordered];
    }

    // Parsing a portable file must never touch a drive, expand a variable or contact a server.
    internal static string OrdinaryPath(string input)
    {
        static InvalidDataException Invalid() =>
            new("Use full paths to files or folders on a drive or share. Skip roots, device names and relative paths.");

        if (input is not { Length: >= 4 and <= 32766 } || input.Any(char.IsControl)) throw Invalid();
        var path = input.Replace('/', '\\').TrimEnd('\\');
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var parts = path[2..].Split('\\');
            if (parts.Length < 3 || parts[0].Contains('@') || parts.Any(part => !SyncPaths.ValidPart(part))
                || parts[1].Equals("pipe", StringComparison.OrdinalIgnoreCase)
                || parts[1].Equals("mailslot", StringComparison.OrdinalIgnoreCase)
                || parts[1].Equals("IPC$", StringComparison.OrdinalIgnoreCase)) throw Invalid();
            return path;
        }
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || path[3..].Split('\\').Any(part => !SyncPaths.ValidPart(part))) throw Invalid();
        return char.IsUpper(path[0]) ? path : char.ToUpperInvariant(path[0]) + path[1..];
    }

    public static FileCollection Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("Choose a collection file up to 28 MiB.");
        if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
        try
        {
            var item = JsonSerializer.Deserialize<Portable>(bytes, Json);
            if (item is not { Format: Format, Paths: not null } || item.Paths.Length > MaximumItems)
                throw new InvalidDataException("Expected a sumafile.collection.v1 file with at most 250,000 paths.");
            return Create(item.Name, item.Paths);
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Check collection line {e.LineNumber + 1}, byte {e.BytePositionInLine + 1}.", e);
        }
    }

    public static FileCollection Read(string file, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var handle = FileRevision.OpenOrdinaryFile(file);
        if (handle.Length > MaximumBytes) throw new InvalidDataException("Choose a collection file up to 28 MiB.");
        byte[] contents = new byte[(int)handle.Length];
        handle.ReadExactly(contents);
        token.ThrowIfCancellationRequested();
        return Parse(contents);
    }

    public string Export(string folder, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var item = Checked();
        var data = JsonSerializer.SerializeToUtf8Bytes(new Portable(Format, item.Name, item.Paths), Json);
        if (data.Length > MaximumBytes) throw new InvalidDataException("This collection is over 28 MiB. Split it before exporting.");
        return NewReport.Write(folder, "SumaFile collection", ".sfcollection.json", stream => stream.Write(data), token);
    }
}
