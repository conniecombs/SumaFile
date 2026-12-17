using System.Text;

namespace SimpleFile.Core;

internal enum DocumentEncoding { Utf8, Utf8Bom, Utf16 }
internal enum DocumentBreaks { Original, Windows, Unix }

/// <summary>One immutable clipboard snapshot, held only while the save dialog is open.</summary>
internal sealed class ClipboardDocument
{
    private const int TextLimit = 16 * 1024 * 1024;
    internal const int ImageLimit = 128 * 1024 * 1024;
    private static readonly Encoding Plain = new UTF8Encoding(false, true);
    private static readonly Encoding Signed = new UTF8Encoding(true, true);
    private static readonly Encoding Wide = new UnicodeEncoding(false, true, true);

    private readonly string? _text;
    private readonly int _utf8Length;
    private readonly int _breaks;
    private readonly int _pairs;
    internal byte[]? Png { get; }
    internal int Width { get; }
    internal int Height { get; }
    internal string Kind { get; }
    internal string Summary { get; }
    internal string Preview { get; } = "";
    internal string Extension => Png is null ? ".txt" : ".png";

    private ClipboardDocument(string text, int fileCount)
    {
        if (text.Length == 0 || text.Contains('\0')) throw new InvalidDataException("Copy plain text first.");
        if (text.Length > TextLimit) throw new InvalidDataException("Copy up to 16 million characters at a time.");
        _text = text;
        _utf8Length = Plain.GetByteCount(text);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('\r' or '\n')) continue;
            _breaks++;
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                _pairs++;
                i++;
            }
        }
        var lines = _breaks + (text[^1] is '\r' or '\n' ? 0 : 1);
        Kind = fileCount > 0 ? "File paths" : "Text";
        Summary = fileCount > 0
            ? (fileCount == 1 ? "1 file path" : $"{fileCount:N0} file paths")
            : (lines == 1 ? "1 line" : $"{lines:N0} lines");
        var end = Math.Min(1800, text.Length);
        if (char.IsHighSurrogate(text[end - 1])) end--;
        Preview = end < text.Length ? text[..end] + "\n…" : text;
    }

    private ClipboardDocument(byte[] png, int width, int height)
    {
        RequireImageSize(width, height, png.Length);
        Png = png;
        Width = width;
        Height = height;
        Kind = "Image";
        Summary = $"{width:N0} × {height:N0} px";
    }

    internal static ClipboardDocument Text(string text) => new(text, 0);

    internal static ClipboardDocument Paths(string[] paths)
    {
        var checkedPaths = ClipboardFiles.Parse(paths);
        if (checkedPaths.Length == 0) throw new InvalidDataException("Copy one or more files first.");
        return new(string.Join("\r\n", checkedPaths), checkedPaths.Length);
    }

    internal static ClipboardDocument Image(byte[] png, int width, int height) => new(png, width, height);

    internal static void RequireImageSize(long width, long height, long length)
    {
        if (width is < 1 or > 32768 || height is < 1 or > 32768 || width * height > 36_000_000
            || length is < 1 or > ImageLimit)
            throw new InvalidDataException("Choose an image up to 36 megapixels and 128 MiB.");
    }

    internal int Size(DocumentEncoding format, DocumentBreaks endings)
    {
        if (Png is not null) return Png.Length;
        var difference = endings switch
        {
            DocumentBreaks.Windows => _breaks - _pairs,
            DocumentBreaks.Unix => -_pairs,
            _ => 0,
        };
        return format == DocumentEncoding.Utf16
            ? 2 * (_text!.Length + difference + 1)
            : _utf8Length + difference + (format == DocumentEncoding.Utf8Bom ? 3 : 0);
    }

    internal string FileName(string input)
    {
        var name = input;
        if (name.Length == 0 || string.IsNullOrWhiteSpace(name) || name != name.Trim())
            throw new InvalidDataException("Enter a file name without leading or trailing spaces.");
        if (Path.GetExtension(name).Length == 0) name += Extension;
        if (!AdvancedRename.IsValidFileName(name) || !SyncPaths.ValidPart(name) || input.EndsWith('.')
            || name.Equals(Extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose a valid file name of up to 255 characters.");
        if (Png is not null && !name.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Use the .png extension for this image.");
        return name;
    }

    internal SavedDocument Save(string folder, string input, DocumentEncoding format, DocumentBreaks endings,
        CancellationToken token = default)
    {
        if (!Path.IsPathFullyQualified(folder) || ArchivePaths.IsInsideArchivePath(folder) || PathRules.IsRecycleBinPath(folder))
            throw new InvalidDataException("Choose a folder on a drive or network share.");
        var path = Path.Combine(folder, FileName(input));
        token.ThrowIfCancellationRequested();
        if (NativePath.Existence(path) == PathExistence.Exists)
            throw new IOException("That name is taken. Pick another name to keep both files.");

        return NewReport.PublishDocument(path, stream =>
        {
            if (Png is not null)
            {
                stream.Write(Png);
                return;
            }

            var encoding = format switch
            {
                DocumentEncoding.Utf8Bom => Signed,
                DocumentEncoding.Utf16 => Wide,
                _ => Plain,
            };
            using var writer = new StreamWriter(stream, encoding, 32 * 1024, leaveOpen: true);
            var text = _text!;
            if (endings == DocumentBreaks.Original)
            {
                writer.Write(text);
                return;
            }

            // Only rewrite CR, LF and CRLF. Leave Unicode paragraph separators intact.
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] is not ('\r' or '\n')) continue;
                token.ThrowIfCancellationRequested();
                writer.Write(text.AsSpan(start, i - start));
                writer.Write(endings == DocumentBreaks.Windows ? "\r\n" : "\n");
                if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                start = i + 1;
            }
            writer.Write(text.AsSpan(start));
        }, token);
    }
}
