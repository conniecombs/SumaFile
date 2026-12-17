using System.Globalization;
using System.Text;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

internal enum ListFormat { Csv, Tsv, Json, Html }

internal sealed record ReportColumn(string Id, string Label, FileExpression? Formula = null)
{
    internal string Key => Formula is not null ? "formula/" + Label : Id == "date" ? "modified" : Id;

    internal static ReportColumn[] Available(ColumnLayout layout)
    {
        var fields = layout.Columns.Where(c => (c.Id == "size" || !c.IsLazy)
            && c.Id != ColumnLayout.DecorationColumnId && !DisplayRule.IsColumn(c.Id))
            .Select(c => new ReportColumn(c.Id, c.Id switch
            {
                "extension" => "Extension",
                "size" => "Bytes",
                "path" => "Full path",
                "parent" => "Parent folder",
                _ => c.Label,
            }));
        var calculated = layout.Rules.Rules.Where(rule => rule.Effect == DisplayEffect.Column)
            .Select(rule => new ReportColumn(rule.ColumnId, rule.Name, FileExpression.Parse(rule.Formula, allowIndex: false)));
        return [.. fields, .. calculated];
    }

    internal object? Value(FileEntry file, FileVariables fields)
    {
        if (Formula is not null)
        {
            try { return Formula.Evaluate(fields); }
            catch (InvalidDataException) { return null; }
        }
        return Id switch
        {
            "size" => file.IsDir ? null : file.Size,
            "date" => file.Modified,
            "created" => file.Created,
            "accessed" => file.Accessed,
            "rating" => fields.Annotation?.Rating is > 0 and var stars ? stars : null,
            "labels" => fields.Labels?.Select(label => label.Name).ToArray() ?? Array.Empty<string>(),
            "note" => fields.Annotation?.Note ?? "",
            "extension" => file.Extension,
            _ => EntryPresentation.ColumnText(file, Id),
        };
    }

    internal static string Text(object? value) => value switch
    {
        null => "",
        string[] labels => string.Join(", ", labels),
        bool flag => flag ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };
}

internal sealed record ReportTotals(int Count, int Folders, decimal FileBytes, int Unavailable);

/// <summary>Read the same ordered listing that the user reviewed. No file content, hydration or plugin calls.</summary>
internal sealed class FileListReport
{
    private readonly SelectionSource _source;
    private readonly IndexRanges _rows;
    private readonly DateTimeOffset _now;
    private readonly ReportColumn[] _columns;
    private readonly bool _headers;

    internal FileListReport(SelectionSource source, IndexRanges rows, IEnumerable<ReportColumn> columns,
        bool headers = true, DateTimeOffset? now = null)
    {
        _source = source;
        _rows = rows;
        _columns = columns.ToArray();
        _headers = headers;
        _now = now ?? DateTimeOffset.Now;
        if (_columns.Length == 0) throw new InvalidDataException("Choose at least one column.");
        if (_columns.Select(c => c.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != _columns.Length)
            throw new InvalidDataException("Two columns have the same heading. Choose one or rename the calculated column.");
        if (_rows.Count == 0) throw new InvalidDataException("Choose at least one row.");
        if (_rows.Runs.Any(range => range.Start < 0 || range.Length > source.Count - range.Start))
            throw SelectionSource.Changed();
    }

    internal Task<List<string[]>> PreviewAsync(CancellationToken token) => Task.Run(async () =>
    {
        var result = new List<string[]>();
        await VisitAsync(values => result.Add(values.Select(ReportColumn.Text).ToArray()), null, token, limit: 5);
        return result;
    }, token);

    internal Task<string> CopyTableAsync(IProgress<int>? progress, CancellationToken token) => Task.Run(async () =>
    {
        using var bytes = new MemoryStream();
        await WriteAsync(bytes, ListFormat.Tsv, progress, token, clipboard: true).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes.GetBuffer(), 0, checked((int)bytes.Length));
    }, token);

    internal Task<(SavedDocument File, ReportTotals Totals)> SaveAsync(string path, ListFormat format,
        IProgress<int>? progress, CancellationToken token) => Task.Run(async () =>
    {
        token.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path) || !AdvancedRename.IsValidFileName(Path.GetFileName(path))
            || !SyncPaths.ValidPart(Path.GetFileName(path)) || ArchivePaths.IsInsideArchivePath(path)
            || !path.EndsWith(Extension(format), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Choose a file name ending in {Extension(format)} in a folder on a drive or share.");
        if (NativePath.Existence(path) == PathExistence.Exists)
            throw new IOException("That name is taken. Pick another name to keep both files.");

        // Writing a stage inside the folder being exported would invalidate its own
        // change watcher. Close this private, delete-on-close spool on every exit.
        var temp = Path.Combine(Path.GetTempPath(), $"sumafile-list-{Guid.NewGuid():N}.tmp");
        using var spool = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
            128 * 1024, FileOptions.DeleteOnClose | FileOptions.SequentialScan);
        var totals = await WriteAsync(spool, format, progress, token).ConfigureAwait(false);
        spool.Position = 0;
        var result = NewReport.PublishDocument(path, output =>
        {
            var buffer = new byte[128 * 1024];
            for (int count; (count = spool.Read(buffer)) != 0;)
            {
                token.ThrowIfCancellationRequested();
                output.Write(buffer, 0, count);
            }
        }, token);
        return (result, totals);
    }, token);

    internal static string Extension(ListFormat format) => format switch
    {
        ListFormat.Csv => ".csv", ListFormat.Tsv => ".tsv", ListFormat.Json => ".json", ListFormat.Html => ".html",
        _ => throw new InvalidDataException("Choose a report format."),
    };

    internal async Task<ReportTotals> WriteAsync(Stream output, ListFormat format, IProgress<int>? progress,
        CancellationToken token, bool clipboard = false)
    {
        token.ThrowIfCancellationRequested();
        using var writer = new ReportWriter(output, format, _columns, _headers, clipboard);
        var totals = await VisitAsync(writer.Row, progress, token).ConfigureAwait(false);
        writer.Finish(totals);
        return totals;
    }

    private async Task<ReportTotals> VisitAsync(Action<object?[]> row, IProgress<int>? progress, CancellationToken token,
        int limit = int.MaxValue)
    {
        var buffer = new object?[_columns.Length];
        var count = 0;
        var folders = 0;
        var missing = 0;
        decimal total = 0;
        IReadOnlyList<FileEntry> page = [];
        var offset = -1;
        var last = _rows.Runs[^1].End;
        foreach (var range in _rows.Runs)
        {
            for (int i = range.Start; i < range.End; i++)
            {
                token.ThrowIfCancellationRequested();
                if (count == limit)
                {
                    _source.EnsureCurrent();
                    return new(count, folders, total, missing);
                }
                if (i >= offset + page.Count)
                {
                    offset = i;
                    page = await _source.ReadPageAsync(i, Math.Min(Math.Min(last - i, 4096), limit - count), token).ConfigureAwait(false);
                }
                var file = page[i - offset];
                var fields = _source.Variables(file, _now, i + 1);
                for (var j = 0; j < _columns.Length; j++)
                {
                    buffer[j] = _columns[j].Value(file, fields);
                    if (_columns[j].Formula != null && buffer[j] is null) missing++;
                }
                row(buffer);
                if (file.IsDir) folders++;
                else total += file.Size;
                if (++count % 4096 == 0) progress?.Report(count);
            }
        }
        token.ThrowIfCancellationRequested();
        _source.EnsureCurrent();
        progress?.Report(count);
        return new(count, folders, total, missing);
    }
}
