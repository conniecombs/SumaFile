using SimpleFile.Ipc;

namespace SimpleFile.Core;

// One refresh, one engine and one watermark. A second transfer can finish or
// an ACK can arrive while the monitor builds its list. It belongs to the next
// scan. Share only the bounded tail with projection, never a whole catalog.
internal sealed class LocalCopyScan
{
    private readonly int _limit;
    private readonly Dictionary<long, LocalCopyPage> _tail = [];
    internal NamedPipeJsonClient Client { get; }
    internal LocalCopyPage First { get; }

    private LocalCopyScan(NamedPipeJsonClient client, LocalCopyPage first, int limit)
    {
        Client = client;
        First = first;
        _limit = limit;
    }

    internal static async Task<LocalCopyScan> StartAsync(NamedPipeJsonClient client, int limit, CancellationToken ct)
    {
        if (limit is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(limit));
        var first = await client.GetLocalCopyPageAsync("", 0, 0, limit, ct).ConfigureAwait(false);
        LocalCopyReplay.ValidatePage(first, "", 0, 0, limit);
        return new(client, first, limit);
    }

    internal async ValueTask<LocalCopyPage> ReadAsync(long after, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (after < 0 || after > First.HighWater) throw new ArgumentOutOfRangeException(nameof(after));
        if (after == 0) return First;
        if (!First.HasMore)
            return First with { Entries = First.Entries[(int)after..], ActiveOperations = null };
        if (_tail.TryGetValue(after, out var cached)) return cached;
        var page = await Client.GetLocalCopyPageAsync(First.Epoch, after, First.HighWater, _limit, ct)
            .ConfigureAwait(false);
        LocalCopyReplay.ValidatePage(page, First.Epoch, after, First.HighWater, _limit);
        if (_tail.Count < 3 && after >= First.HighWater - 3 * _limit) _tail.Add(after, page);
        return page;
    }

    // Older peers omit the active list. Recover it only through this watermark.
    internal async Task<Guid[]> ActiveAsync(CancellationToken ct)
    {
        if (First.ActiveOperations is { } live) return live.Select(id => Guid.ParseExact(id, "N")).ToArray();
        var states = new Dictionary<string, int>(StringComparer.Ordinal);
        var page = First;
        while (true)
        {
            foreach (var change in page.Entries)
            {
                var phase = LocalCopyReplay.Phase(change.State);
                if (phase != states.GetValueOrDefault(change.OperationId) + 1)
                    throw new InvalidDataException("The copy history is inconsistent.");
                states[change.OperationId] = phase;
            }
            if (!page.HasMore) break;
            page = await ReadAsync(page.NextSequence, ct).ConfigureAwait(false);
        }
        var active = states.Where(entry => entry.Value == 1).Select(entry => Guid.ParseExact(entry.Key, "N")).ToArray();
        if (active.Length > 64) throw new InvalidDataException("Too many outstanding copies.");
        Array.Reverse(active);
        return active;
    }

    internal async Task<IEnumerable<Guid>> RecentOperationsAsync(long previous, int count, CancellationToken ct)
    {
        // Already displayed rows keep their positions until a newer event
        // moves them to the front. Each operation emits at most three events.
        var ids = new List<Guid>();
        var after = Math.Max(Math.Max(0, previous), First.HighWater - 3L * count);
        while (after < First.HighWater)
        {
            var page = await ReadAsync(after, ct).ConfigureAwait(false);
            foreach (var entry in page.Entries) ids.Add(Guid.ParseExact(entry.OperationId, "N"));
            after = page.NextSequence;
        }
        // Remember inserts at the front. Replay the most recent occurrence
        // of each ID oldest first, without evicting still-visible monitors.
        ids.Reverse();
        return ids.Distinct().Take(count).Reverse();
    }
}
