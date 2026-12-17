using System.Text.Json;
using System.Text.Json.Serialization;
using SimpleFile.Core.Storage;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

public sealed partial class SyncPlan
{
    // A report records preview decisions, never claims they were applied, and
    // cannot be imported for execution. Read the reviewed database in ID order
    // so exporting a large tree doesn't materialize the whole set in memory.
    public Task<string> ExportReviewAsync(string directory, CancellationToken token = default) => Task.Run(() =>
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.CompareExchange(ref _running, 4, 0) != 0) throw new InvalidOperationException("The plan is busy.");
        try
        {
            var folder = SyncPaths.ReportFolder(directory, Pair.Left, Pair.Right, _resolvedLeft, _resolvedRight);
            using var db = new LocalDatabase(_file, token, readOnly: true);
            using var rows = db.Prepare($"""
                SELECT i.path,i.lk,i.ls,i.lt,i.lx,i.rk,i.rs,i.rt,i.rx,i.protected,c.original,c.action,c.note
                FROM items i LEFT JOIN changes c ON c.id=i.id ORDER BY i.id
                """);
            return NewReport.Write(folder, "SumaFile sync preview", ".json", stream =>
            {
                using var json = new Utf8JsonWriter(stream);
                json.WriteStartObject();
                json.WriteString("format", "sumafile.sync-preview.v1");
                json.WriteString("exportedUtc", DateTimeOffset.UtcNow);
                json.WriteString("name", Pair.Name);
                json.WriteString("left", Pair.Left);
                json.WriteString("right", Pair.Right);
                json.WriteString("direction", Pair.Mode.ToString());
                json.WriteString("comparison", Pair.CompareContents ? "SHA-256" : Pair.SizeOnly ? "size" : "size and date");
                json.WriteBoolean("permanent", Pair.Permanent);
                json.WriteBoolean("hasHistory", HasHistory);
                json.WritePropertyName("summary");
                JsonSerializer.Serialize(json, Summary, ReportOptions);
                json.WriteStartArray("items");
                void Side(string name, int index)
                {
                    var kind = (SyncEntryKind)rows.Int(index);
                    if (kind == SyncEntryKind.Missing) return;
                    json.WriteStartObject(name);
                    json.WriteString("kind", kind.ToString());
                    if (kind == SyncEntryKind.File)
                    {
                        json.WriteNumber("bytes", rows.Long(index + 1));
                        json.WriteString("modifiedUtc", new DateTime(rows.Long(index + 2), DateTimeKind.Utc));
                        if (rows.String(index + 3) is { } hash) json.WriteString("sha256", hash);
                    }
                    else if (kind is SyncEntryKind.FileLink or SyncEntryKind.DirectoryLink)
                        json.WriteString("target", rows.String(index + 3));
                    json.WriteEndObject();
                }
                while (rows.Read())
                {
                    var original = (SyncAction)rows.Int(10);
                    var action = (SyncAction)rows.Int(11);
                    if (rows.Int(9) != 0) action = original = SyncAction.Blocked;
                    json.WriteStartObject();
                    json.WriteString("path", rows.Text(0));
                    json.WriteString("action", action.ToString());
                    if (original != action) json.WriteString("proposed", original.ToString());
                    if (rows.String(12) is { } note) json.WriteString("note", note);
                    Side("left", 1);
                    Side("right", 5);
                    json.WriteEndObject();
                    if (json.BytesPending >= 128 * 1024) json.Flush();
                }
                json.WriteEndArray();
                json.WriteEndObject();
            }, token);
        }
        finally { Interlocked.Exchange(ref _running, 0); }
    }, token);

    private static readonly JsonSerializerOptions ReportOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<SyncGroup>() },
    };

    internal Task<FileComparison> CompareFilesAsync(long rowId,
        Func<string, string, CancellationToken, Task<FileComparison>> compare, CancellationToken token) => Task.Run(async () =>
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Interlocked.CompareExchange(ref _running, 5, 0) != 0) throw new InvalidOperationException("The plan is busy.");
        try
        {
            using var db = new LocalDatabase(_file, token, readOnly: true);
            using var query = db.Prepare($"SELECT {Columns}{Joined}WHERE c.id=? AND i.protected=0");
            if (!query.Bind(1, rowId).Read() || ReadRow(query) is not
                { CanReview: true, Left.Kind: SyncEntryKind.File, Right.Kind: SyncEntryKind.File } row)
                throw new InvalidOperationException("Choose two regular files from the review.");
            var left = SyncPaths.Resolve(Pair.Left, row.Path);
            var right = SyncPaths.Resolve(Pair.Right, row.Path);
            FileStream Open(string root, string path, SyncStamp stamp, long changed, string? expected)
            {
                if (SyncPaths.Current(root, path, Pair.IncludeHidden) != stamp ||
                    changed != 0 && FileRevision.ChangeTime(path) != changed)
                    throw new IOException("A file changed since the preview. Compare the folders again.");
                var handle = FileRevision.OpenOrdinaryFile(path);
                try
                {
                    if (Pair.CompareContents && FileDigest.Read(handle, token) != expected)
                        throw new IOException("The contents changed since the preview. Compare the folders again.");
                    return handle;
                }
                catch { handle.Dispose(); throw; }
            }
            using var a = Open(Pair.Left, left, row.Left, row.LeftChange, row.LeftHash);
            using var b = Open(Pair.Right, right, row.Right, row.RightChange, row.RightHash);
            return await compare(left, right, token).ConfigureAwait(false);
        }
        finally { Interlocked.Exchange(ref _running, 0); }
    }, token);
}
