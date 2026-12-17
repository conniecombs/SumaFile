using System.Security.Cryptography;
using System.Text;

namespace SimpleFile.Core;

public enum ChecksumAlgorithm { Sha256, Sha512 }

public sealed record ChecksumRecord(string Name, string Digest);

/// <summary>Portable UTF-8 SHA lists. Parse every path before opening any listed file.</summary>
public static class ChecksumFormat
{
    internal const int MaxEntries = 250_000;
    internal const int MaxBytes = 64 * 1024 * 1024;
    private const int MaxLine = 33_000;
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    public static string Extension(this ChecksumAlgorithm algorithm) => algorithm switch
    {
        ChecksumAlgorithm.Sha256 => ".sha256",
        ChecksumAlgorithm.Sha512 => ".sha512",
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm))
    };

    internal static HashAlgorithmName AlgorithmName(this ChecksumAlgorithm algorithm) => algorithm switch
    {
        ChecksumAlgorithm.Sha256 => HashAlgorithmName.SHA256,
        ChecksumAlgorithm.Sha512 => HashAlgorithmName.SHA512,
        _ => throw new ArgumentOutOfRangeException(nameof(algorithm))
    };

    public static bool IsManifest(string path) => Path.GetExtension(path).ToLowerInvariant() is ".sha256" or ".sha512";

    public static string OutputName(string input, ChecksumAlgorithm algorithm)
    {
        if (!AdvancedRename.IsValidFileName(input) || !SyncPaths.ValidPart(input))
            throw new InvalidDataException("Enter a valid checksum file name, without a folder path.");
        var stem = IsManifest(input) ? Path.GetFileNameWithoutExtension(input) : input;
        var output = stem + algorithm.Extension();
        if (stem.Length == 0 || !AdvancedRename.IsValidFileName(output))
            throw new InvalidDataException("Choose a shorter checksum file name.");
        return output;
    }

    // Never normalize a parent component away. Absolute paths, drive-relative
    // paths, alternate streams and Windows device names are rejected outright.
    internal static string Relative(string name)
    {
        var relative = name.Replace('\\', '/');
        var start = 0;
        while (relative.AsSpan(start).StartsWith("./", StringComparison.Ordinal)) start += 2;
        relative = relative[start..];
        if (relative.Length is 0 or > 32700 || relative.Split('/').Any(part =>
            part.Length > 255 || !SyncPaths.ValidPart(part) || !AdvancedRename.IsValidFileName(part)))
            throw new InvalidDataException("A checksum entry must be a relative file path inside the manifest folder.");
        return relative;
    }

    public static IReadOnlyList<ChecksumRecord> Parse(Stream stream, ChecksumAlgorithm algorithm, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (stream.CanSeek && stream.Length > MaxBytes) throw new InvalidDataException("The checksum file exceeds 64 MiB.");
        var prefix = algorithm.AlgorithmName().Name + " (";
        int width = algorithm == ChecksumAlgorithm.Sha256 ? 64 : 128;
        using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false, 16 * 1024, leaveOpen: true);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<ChecksumRecord>();
        var line = new StringBuilder();
        var buffer = new char[8192];
        int number = 0;
        long bytes = 0;
        void ProcessLine()
        {
            number++;
            var value = line.ToString();
            if (!stream.CanSeek && (bytes += Utf8.GetByteCount(value) + 1) > MaxBytes)
                throw new InvalidDataException("The checksum file exceeds 64 MiB.");
            value = value.TrimEnd('\r');
            line.Clear();
            if (number == 1 && value.StartsWith('\uFEFF')) value = value[1..];
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith('#')) return;
            string digest;
            string path;
            if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                value.LastIndexOf(") = ", StringComparison.Ordinal) is var split && split > prefix.Length)
            {
                digest = value[(split + 4)..];
                path = value[prefix.Length..split];
            }
            else if (value.Length > width + 2 && value[width] == ' ' && value[width + 1] is ' ' or '*')
            {
                digest = value[..width];
                path = value[(width + 2)..];
            }
            else throw new InvalidDataException($"Invalid checksum format at line {number:N0}.");
            if (digest.Length != width || !digest.All(char.IsAsciiHexDigit))
                throw new InvalidDataException($"Invalid checksum at line {number:N0}.");
            try { path = Relative(path); }
            catch (InvalidDataException e) { throw new InvalidDataException($"Line {number:N0}. {e.Message}", e); }
            if (!names.Add(path)) throw new InvalidDataException($"Repeated path at line {number:N0}.");
            if (result.Count == MaxEntries) throw new InvalidDataException($"A manifest can contain up to {MaxEntries:N0} files.");
            result.Add(new(path, digest.ToUpperInvariant()));
        }

        int n;
        while ((n = reader.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < n; i++)
            {
                if (buffer[i] == '\n') ProcessLine();
                else if (line.Length < MaxLine) line.Append(buffer[i]);
                else throw new InvalidDataException($"Checksum line {number + 1:N0} is too long.");
            }
        }
        if (line.Length != 0) ProcessLine();
        if (result.Count == 0) throw new InvalidDataException("The manifest contains no checksums.");
        return result;
    }
}
