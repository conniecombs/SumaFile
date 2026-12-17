using System.Net;
using System.Text;
using System.Text.Json;

namespace SimpleFile.Core;

internal static class DelimitedText
{
    internal static string Field(string value, char separator = ',', bool isText = true)
    {
        // Quoting alone doesn't prevent a spreadsheet interpreting a file name
        // or a pasted note as a formula. Keep typed negative numbers numeric.
        if (isText && value.Length > 0)
        {
            var span = value.AsSpan().TrimStart();
            while (!span.IsEmpty && span[0] is '\uFEFF' or '\u200B') span = span[1..].TrimStart();
            if (value[0] is '\t' or '\r' or '\n' || !span.IsEmpty && "=+-@＝＋－＠".Contains(span[0]))
                value = "'" + value;
        }
        return value.AsSpan().IndexOfAny('"', '\r', '\n') >= 0 || value.Contains(separator)
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }
}

internal sealed class ReportWriter : IDisposable
{
    private readonly Stream _output;
    private readonly ListFormat _format;
    private readonly ReportColumn[] _columns;
    private readonly Utf8JsonWriter? _json;
    private readonly StreamWriter? _text;
    private readonly bool _clipboard;

    internal ReportWriter(Stream output, ListFormat format, ReportColumn[] columns, bool headers, bool clipboard)
    {
        _output = output;
        _format = format;
        _columns = columns;
        _clipboard = clipboard;
        if (format == ListFormat.Json)
        {
            _json = new Utf8JsonWriter(output);
            _json.WriteStartArray();
            return;
        }

        var bom = !clipboard && format is ListFormat.Csv or ListFormat.Tsv;
        _text = new StreamWriter(output, new UTF8Encoding(bom, true), 32 * 1024, leaveOpen: true);
        if (format == ListFormat.Html)
        {
            _text.Write(HtmlHeader);
            foreach (var column in columns) _text.Write($"<th scope=\"col\">{WebUtility.HtmlEncode(column.Label)}</th>");
            _text.Write("</tr></thead><tbody>\n");
        }
        else if (headers)
        {
            WriteDelimited(columns.Select(column => (object?)column.Label).ToArray());
        }
    }

    internal void Row(object?[] values)
    {
        if (_json is not null)
        {
            _json.WriteStartObject();
            for (var i = 0; i < values.Length; i++)
            {
                _json.WritePropertyName(_columns[i].Key);
                switch (values[i])
                {
                    case null: _json.WriteNullValue(); break;
                    case decimal number: _json.WriteNumberValue(number); break;
                    case ulong size: _json.WriteNumberValue(size); break;
                    case int rating: _json.WriteNumberValue(rating); break;
                    case bool boolean: _json.WriteBooleanValue(boolean); break;
                    case string[] labels:
                        _json.WriteStartArray();
                        foreach (var name in labels) _json.WriteStringValue(name);
                        _json.WriteEndArray();
                        break;
                    default: _json.WriteStringValue(ReportColumn.Text(values[i])); break;
                }
            }
            _json.WriteEndObject();
            if (_json.BytesPending > 65536) _json.Flush();
        }
        else if (_format == ListFormat.Html)
        {
            _text!.Write("<tr>");
            foreach (var value in values)
            {
                _text.Write(value is int or ulong or decimal ? "<td class=\"num\">" : "<td>");
                _text.Write(WebUtility.HtmlEncode(ReportColumn.Text(value)));
                _text.Write("</td>");
            }
            _text.Write("</tr>\n");
        }
        else WriteDelimited(values);
        CheckSize();
    }

    private void WriteDelimited(object?[] values)
    {
        var separator = _format == ListFormat.Csv ? ',' : '\t';
        for (int i = 0; i < values.Length; i++)
        {
            if (i != 0) _text!.Write(separator);
            _text!.Write(DelimitedText.Field(ReportColumn.Text(values[i]), separator, values[i] is string or string[]));
        }
        _text!.Write("\r\n");
    }

    internal void Finish(ReportTotals totals)
    {
        if (_format == ListFormat.Html)
        {
            _text!.Write("</tbody></table></main>");
            _text.Write($"<footer>{totals.Count:N0} items · {totals.Folders:N0} folders · {totals.FileBytes:N0} bytes in files");
            if (totals.Unavailable > 0) _text.Write($" · {totals.Unavailable:N0} calculated values unavailable");
            _text.Write("</footer></body></html>");
        }
        _json?.WriteEndArray();
        _json?.Flush();
        _text?.Flush();
        CheckSize();
    }

    private void CheckSize()
    {
        if (_clipboard && _output.Position > 16 * 1024 * 1024)
            throw new InvalidDataException("The table exceeds 16 MiB. Save it as a file instead.");
        if (_output.Position > 512L * 1024 * 1024)
            throw new InvalidDataException("The report exceeds 512 MiB. Choose fewer rows or columns.");
    }

    public void Dispose()
    {
        _text?.Dispose();
        _json?.Dispose();
    }

    private const string HtmlHeader = """
        <!doctype html><html lang="en"><head><meta charset="utf-8">
        <meta name="viewport" content="width=device-width,initial-scale=1">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
        <title>File list · SumaFile</title>
        <style>
        :root{color-scheme:light dark;font:14px/1.45 "Segoe UI",sans-serif;--ink:#1b2840;--bg:#fff;--stripe:#f1f5f9;--accent:#125969}
        @media(prefers-color-scheme:dark){:root{--ink:#e3e9ef;--bg:#10191f;--stripe:#192831;--accent:#115970}}
        body{background:var(--bg);color:var(--ink);margin:2rem}h1{font-size:1.55rem}small{font-weight:400;margin-left:.6rem}
        table{border-collapse:collapse;width:100%;text-align:left}th,td{padding:.5rem .8rem;vertical-align:top}
        td{white-space:pre-wrap;overflow-wrap:anywhere;min-width:5em}tr:nth-child(even){background:var(--stripe)}
        th{background:var(--accent);color:white;position:sticky;top:0}.num{font-variant-numeric:tabular-nums;text-align:right}
        footer{margin:1rem 0;font-weight:600}
        @media print{@page{size:landscape;margin:12mm}body{margin:0;font-size:9pt;color:black;background:white}
        th{position:static;border-bottom:1pt solid black;color:black;background:white}td{min-width:0}tr{break-inside:avoid}}
        </style></head><body><h1>File list<small>SumaFile</small></h1><main><table><thead><tr>
        """;
}
