using System.IO.Compression;
using System.Text.Json;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// In-memory, per-pass evidence for the lifetime of a Transfers row. Retain a
/// compressed copy, never a reference to mutable retry/undo state or a persistent path log.
/// </summary>
public sealed class TransferEvidence
{
    internal const int DefaultLimit = 8 * 1024 * 1024;
    private readonly int _limit;
    private readonly List<byte[]> _passes = [];
    private readonly List<TransferPassInfo> _counts = [];
    internal TransferReview Review(bool move) => new(move, _passes.ToArray(), _counts.ToArray());
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private DateTimeOffset _finished;
    private int _remaining;
    public int PassCount => _passes.Count;
    public int StoredBytes => _limit - _remaining;
    public bool Summarized { get; private set; }

    public TransferEvidence() : this(DefaultLimit) { }
    internal TransferEvidence(int limit) => _remaining = _limit = limit;

    /// <summary>
    /// The runner awaits one pass before it reuses any data for the next.
    /// An unavailable or oversized detail block must never change the transfer outcome.
    /// </summary>
    public async Task CaptureAsync(TransferBatchOutcome pass)
    {
        var timestamp = DateTimeOffset.UtcNow;
        var metadataOmitted = 0;
        long children = 0;
        foreach (var item in pass.Committed)
        {
            if (item.StreamsOmitted) metadataOmitted++;
            if (item.Changes is { } changes)
                children += changes.Files.LongLength + changes.CreatedDirectories.LongLength
                    + changes.RemovedSourceDirectories.LongLength;
        }
        var summary = new
        {
            atUtc = timestamp,
            operationId = pass.OperationId,
            status = pass.Status,
            committed = pass.Committed.Length,
            skipped = pass.Skipped.Length,
            failed = pass.Failed.Length,
            pending = pass.Pending.Length,
            kept = pass.KeptFiles.Length,
            metadataOmitted,
        };
        byte[]? detail = null;
        if (_remaining > 0)
        {
            try
            {
                detail = await Task.Run(() => Pack(new
                {
                    summary,
                    committed = pass.Committed.Select(Entry),
                    skipped = pass.Skipped.Select(Entry),
                    failures = pass.Failed,
                    pending = pass.Pending,
                    kept = pass.KeptFiles.Select(file => new { source = file.Source, destination = file.Destination, bytes = file.Bytes }),
                }, _remaining)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or JsonException or InvalidOperationException or NotSupportedException)
            {
                // Keep the counts even if the details could not be encoded.
            }
        }

        var countOnly = detail is null;
        if (countOnly)
        {
            Summarized = true;
            _remaining = 0;
            detail = Pack(new { summary, detailUnavailable = true }, int.MaxValue)!;
        }
        else _remaining -= detail!.Length;
        _passes.Add(detail!);
        _counts.Add(new(summary.committed, summary.skipped, summary.failed, summary.pending, summary.kept,
            summary.metadataOmitted, countOnly, children));
        _finished = timestamp;
    }

    private static object Entry(TransferResult item) => new
    {
        source = item.Source, destination = item.Destination,
        metadataOmitted = item.StreamsOmitted,
        additions = item.Changes is { } changes ? new
        {
            files = changes.Files,
            createdDirectories = changes.CreatedDirectories,
            removedSourceDirectories = changes.RemovedSourceDirectories,
        } : null,
    };

    // Limit the compressed spool itself. A huge receipt with incompressible
    // names must not allocate an equally huge buffer before falling back to counts.
    private sealed class LimitExceeded : IOException { }
    private sealed class CappedStream(int limit) : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > limit - Position) throw new LimitExceeded();
            base.Write(buffer);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > limit - Position) throw new LimitExceeded();
            base.Write(buffer, offset, count);
        }
    }

    private static byte[]? Pack<T>(T data, int limit)
    {
        try
        {
            using var buffer = new CappedStream(limit);
            using (var zip = new DeflateStream(buffer, CompressionLevel.Fastest, true))
                JsonSerializer.Serialize(zip, data);
            return buffer.ToArray();
        }
        catch (LimitExceeded) { return null; }
    }

    public Task<string> ExportAsync(string folder, TransferOperationViewModel operation, CancellationToken token = default)
    {
        if (!operation.IsTerminal || operation.IsExternal || PassCount == 0)
            throw new InvalidOperationException("Choose a finished file transfer with a report.");
        var job = new
        {
            id = operation.Id,
            action = operation.Move ? "move" : "copy",
            startedUtc = _started,
            lastPassUtc = _finished,
            status = operation.Status.ToString(),
            error = operation.ErrorMessage,
            destination = operation.Destination,
            selectedSources = operation.Sources,
            reportedBytes = operation.BytesWritten,
            summarized = Summarized,
        };
        var snapshots = _passes.ToArray();
        return Task.Run(() => NewReport.Write(folder, "SumaFile transfer", ".json", stream =>
        {
            stream.Write("{\"format\":\"sumafile.transfer.v1\",\"job\":"u8);
            JsonSerializer.Serialize(stream, job);
            stream.Write(",\"passes\":["u8);
            var chunk = new byte[64 * 1024];
            for (int i = 0; i < snapshots.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (i != 0) stream.WriteByte((byte)',');
                using var input = new MemoryStream(snapshots[i], writable: false);
                using var zip = new DeflateStream(input, CompressionMode.Decompress);
                int count;
                while ((count = zip.Read(chunk)) > 0)
                {
                    token.ThrowIfCancellationRequested();
                    stream.Write(chunk.AsSpan(0, count));
                }
            }
            stream.Write("]}\n"u8);
        }, token), token);
    }
}
