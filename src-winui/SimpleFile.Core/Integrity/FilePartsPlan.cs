using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SimpleFile.Core;

internal sealed record PartInput(string Path, long Length, string Revision, string? Digest = null)
{
    internal static PartInput Read(string path, string? digest = null)
    {
        var revision = FileRevision.Read(path);
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException($"Choose an ordinary file. {path}");
        if (revision.Length == 0) throw new IOException($"Cannot identify {info.Name}.");
        return new(path, info.Length, revision, digest);
    }

    internal FileStream Open()
    {
        var file = FileRevision.OpenOrdinaryFile(Path);
        try
        {
            if (file.Length != Length || FileRevision.ViewerVersion(file) != Revision)
                throw new IOException($"{System.IO.Path.GetFileName(Path)} changed after the preview. Review the files again.");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }
}

internal sealed record PartManifest(string Format, string Name, long Length, long PartSize, string Sha256, string[] Parts)
{
    internal const string Schema = "sumafile.parts.v1";
    internal const string Extension = ".sfparts.json";
    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        MaxDepth = 4,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
    };

    internal static PartManifest Load(PartInput source, string stem)
    {
        if (source.Length is < 1 or > 1_048_576)
            throw new InvalidDataException("Expected a parts manifest up to 1 MiB.");
        using var file = source.Open();
        PartManifest? entry;
        try { entry = JsonSerializer.Deserialize<PartManifest>(file, Json); }
        catch (JsonException e) { throw new InvalidDataException("Cannot read the parts manifest.", e); }
        // Derive every input and the suggested filename from the selected
        // filename. A manifest never supplies a path to read or create.
        if (entry is null || entry.Format != Schema || !string.Equals(entry.Name, stem, StringComparison.Ordinal)
            || !FilePartsPlan.IsDigest(entry.Sha256) || entry.Parts is null
            || entry.Parts.Length != FilePartsPlan.CountFor(entry.Length, entry.PartSize)
            || !entry.Parts.All(FilePartsPlan.IsDigest))
            throw new InvalidDataException("Invalid part names, sizes, count or SHA-256 in the manifest.");
        return entry;
    }
}

/// <summary>A bounded preview bound to exact file revisions. The input is never deleted.</summary>
internal sealed record FilePartsPlan(string Name, long Length, long PartSize, int Count,
    PartInput? Source, PartInput? Manifest, PartInput[] Inputs, string? Digest)
{
    internal const int Limit = 9_999;
    internal bool Splitting => Source is not null;
    internal bool VerifiedSet => Digest is not null;
    internal string SuggestedName => Splitting ? Name + ".parts" : Name;
    internal string PartName(int index) => Name + "." + (index + 1).ToString(Count > 999 ? "D4" : "D3", CultureInfo.InvariantCulture);
    internal long SizeAt(int index) => index == Count - 1 ? Length - PartSize * index : PartSize;
    internal static bool IsDigest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);

    internal static int CountFor(long length, long size)
    {
        if (length < 0 || size < 1) throw new InvalidDataException("Choose a positive part size.");
        long count = length == 0 ? 1 : 1 + (length - 1) / size;
        if (count > Limit) throw new InvalidDataException($"Increase the part size to keep at most {Limit:N0} parts.");
        return (int)count;
    }

    internal static string OrdinaryName(string name)
    {
        if (!SyncPaths.ValidPart(name) || name.Length > 255 || name.Any(c => c is >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069'))
            throw new InvalidDataException("Choose a valid file or folder name up to 255 characters.");
        return name;
    }

    internal static string? Stem(string name)
    {
        if (name.EndsWith(PartManifest.Extension, StringComparison.OrdinalIgnoreCase))
            return name[..^PartManifest.Extension.Length];
        var ext = Path.GetExtension(name);
        return ext.Length is 4 or 5 && ext[1..].All(char.IsAsciiDigit) ? name[..^ext.Length] : null;
    }

    internal static FilePartsPlan Split(string source, long size)
    {
        var entry = PartInput.Read(SyncPaths.Root(source));
        var name = OrdinaryName(Path.GetFileName(source));
        OrdinaryName(name + PartManifest.Extension);
        return new(name, entry.Length, size, CountFor(entry.Length, size), entry, null, [], null);
    }

    internal static FilePartsPlan Inspect(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        path = SyncPaths.Root(path);
        var folder = Path.GetDirectoryName(path) ?? throw new InvalidDataException("Choose a numbered part or a manifest.");
        var stem = OrdinaryName(Stem(Path.GetFileName(path)) ?? "");
        var manifestPath = Path.Combine(folder, OrdinaryName(stem + PartManifest.Extension));
        var manifest = NativePath.Existence(manifestPath) == PathExistence.Missing ? null : PartInput.Read(manifestPath);
        var metadata = manifest is null ? null : PartManifest.Load(manifest, stem);
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0, IgnoreInaccessible = false, MatchType = MatchType.Simple,
            MatchCasing = MatchCasing.CaseInsensitive,
        };
        var members = new Dictionary<int, string>();
        var selected = manifest is not null && path == manifest.Path;
        foreach (var file in Directory.EnumerateFileSystemEntries(folder, stem + ".*", options))
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileName(file);
            if (!name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = name.AsSpan(stem.Length + 1);
            if (suffix.Length is not (3 or 4) || suffix.IndexOfAnyExceptInRange('0', '9') >= 0) continue;
            var index = int.Parse(suffix, CultureInfo.InvariantCulture);
            if (index == 0 || !members.TryAdd(index, file))
                throw new InvalidDataException("Duplicate numbers or a .000 part. Use one set numbered from 001.");
            selected |= file == path;
        }
        if (!selected) throw new FileNotFoundException("The selected part or manifest was not found.", path);
        if (members.Count == 0 || metadata is not null && members.Count != metadata.Parts.Length)
            throw new InvalidDataException("The set has missing or additional parts. Check the manifest and numbered files.");
        var inputs = new PartInput[members.Count];
        long length = 0;
        var size = metadata?.PartSize ?? 0;
        for (int i = 0; i < inputs.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (!members.TryGetValue(i + 1, out var file))
                throw new InvalidDataException($"Missing part {i + 1:N0}.");
            var item = inputs[i] = PartInput.Read(file, metadata?.Parts[i]);
            if (i == 0 && metadata is null) size = Math.Max(item.Length, 1);
            var final = i == inputs.Length - 1;
            if ((!final && item.Length != size) || item.Length > size || (item.Length == 0 && inputs.Length > 1))
                throw new InvalidDataException($"Unexpected part size. {Path.GetFileName(file)}");
            length = checked(length + item.Length);
        }
        if (metadata is not null && metadata.Length != length)
            throw new InvalidDataException("The total size differs from the manifest.");
        var plan = new FilePartsPlan(stem, length, size, inputs.Length, null, manifest, inputs, metadata?.Sha256);
        for (int i = 0; i < inputs.Length; i++)
            if (Path.GetFileName(inputs[i].Path) != plan.PartName(i))
                throw new InvalidDataException($"Expected {plan.PartName(i)}. Use consistent names and numbering.");
        return plan;
    }
}
