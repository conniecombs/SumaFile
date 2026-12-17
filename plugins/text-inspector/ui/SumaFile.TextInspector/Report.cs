using System.Text;

namespace SumaFile.TextInspector;

internal sealed record Report(string Format, int Lines, int Windows, int Unix, int Classic, int Trailing, bool FinalNewline)
{
    public const int MaxBytes = 16 * 1024 * 1024;
    private static readonly Encoding[] Marked =
    [
        new UTF32Encoding(true, true, true), new UTF32Encoding(false, true, true),
        new UTF8Encoding(true, true), new UnicodeEncoding(true, true, true), new UnicodeEncoding(false, true, true),
    ];

    public static string Describe(string? active, IReadOnlyList<string> paths, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (paths.Count != 1 || (File.GetAttributes(paths[0]) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Offline)) != 0)
            throw new InvalidDataException("Select one available text file. Links and online-only files are skipped.");
        using var file = File.OpenRead(paths[0]);
        if (file.Length > MaxBytes) throw new InvalidDataException("Choose a text file up to 16 MiB.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var report = Analyze(bytes, ct);
        return $"{Path.GetFileName(paths[0])}\n{report.Format}  ·  {bytes.Length:N0} bytes\n\n" +
            $"{report.Lines:N0} lines\n{report.Windows:N0} CRLF  ·  {report.Unix:N0} LF  ·  {report.Classic:N0} CR\n" +
            $"{report.Trailing:N0} lines with trailing spaces or tabs\n" +
            (report.FinalNewline ? "Ends with a newline" : "No final newline");
    }

    internal static Report Analyze(byte[] data, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var bom = Marked.FirstOrDefault(enc => data.AsSpan().StartsWith(enc.Preamble));
        var encoding = bom ?? new UTF8Encoding(false, true);
        string text;
        try { text = encoding.GetString(data.AsSpan(encoding.Preamble.Length)); }
        catch (DecoderFallbackException e)
        {
            throw new InvalidDataException("Choose UTF-8 text, or UTF-16 or UTF-32 with a byte order mark.", e);
        }
        var win = 0;
        var unix = 0;
        var classic = 0;
        var spaces = 0;
        var trailing = false;
        for (var index = 0; index < text.Length; index++)
        {
            if ((index & 0x3fff) == 0) ct.ThrowIfCancellationRequested();
            var c = text[index];
            if (c == '\0') throw new InvalidDataException("This file contains null characters and may be binary.");
            if (c is '\r' or '\n')
            {
                if (trailing) spaces++;
                if (c == '\n') unix++;
                else if (index + 1 < text.Length && text[index + 1] == '\n') { index++; win++; }
                else classic++;
            }
            trailing = c is ' ' or '\t';
        }
        if (trailing) spaces++;
        var final = text.Length != 0 && text[^1] is '\r' or '\n';
        var lines = win + unix + classic + (text.Length == 0 || final ? 0 : 1);
        var format = encoding.WebName.ToUpperInvariant() + (bom != null ? " with BOM" : " without BOM");
        return new(format, lines, win, unix, classic, spaces, final);
    }
}
