using SimpleFile.Core.Storage;

namespace SimpleFile.Core;

// A later transfer can legitimately consume a returned source or replace
// the visible copy. Follow only exact revisions from acknowledged tickets.
// Filenames, file contents and queue enumeration order cannot prove a handoff.
internal sealed class PilotMoveLocations(string profile)
{
    internal readonly record struct Location(string Path, string Revision, bool Folder = false);
    private readonly record struct Step(long Sequence, Location Current);

    private readonly Dictionary<string, long> _order = new(StringComparer.Ordinal);
    private readonly Dictionary<Location, Step> _next = [];
    private readonly Dictionary<string, Step> _visible = new(StringComparer.Ordinal);
    private readonly List<(Guid Id, PilotExchangeSnapshot.State Pair)> _moves = [];

    internal void SetOrder(string operation, long sequence)
    {
        if (sequence <= 0 || !_order.TryAdd(operation, sequence))
            throw new InvalidDataException("Invalid terminal operation order.");
    }

    internal void Record(LocalDatabase db, Guid id, long version, PilotExchangeSnapshot.State? pair,
        List<string>? actions)
    {
        using var result = db.Prepare("""
            SELECT p.source,p.destination,a.source_revision,a.revision
            FROM proposal p CROSS JOIN copy_attempt a
            WHERE p.accepted=1 AND a.sequence=2 AND a.acknowledged=1 AND a.status='completed'
            """);
        if (!result.Read()) return;
        var operation = id.ToString("N");
        if (!_order.TryGetValue(operation, out var sequence))
            throw new InvalidDataException("Missing terminal operation.");
        var source = result.Text(0);
        var destination = result.Text(1);
        var selected = result.Text(2);
        var published = actions?.LastOrDefault() ?? result.Text(3);
        var undone = actions?.Count % 2 == 1;
        if (result.Read()) throw new InvalidDataException("Ambiguous terminal operation.");

        void Publish(Location location)
        {
            if (!_visible.TryGetValue(location.Path, out var prior) || prior.Sequence < sequence)
                _visible[location.Path] = new(sequence, location);
        }

        void Relocate(Location before, Location after)
        {
            if (!LocalCopyPilot.SameMovedFile(before.Revision, after.Revision) ||
                !_next.TryAdd(before, new(sequence, after)))
                throw new InvalidDataException("Conflicting transfer history.");
        }

        if (version == 7)
        {
            var current = new Location(undone ? source : destination, published);
            Relocate(new(source, selected), current);
            Publish(current);
            return;
        }
        if (pair is not null)
        {
            var move = version == 10;
            if (move) _moves.Add((id, pair));
            var from = move ? source : destination;
            var retained = Path.Combine(profile, move ? $"move-{operation}.kept" : $"replace-{operation}.kept");
            var current = new Location(undone ? from : retained, pair.Original);
            Relocate(new(from, pair.SelectedOriginal), current);
            if (undone) Publish(current);
        }
        // A checked folder creation can reuse the name vacated by Undo.
        if (!undone) Publish(new(destination, published, Folder: version == 11));
    }

    internal Location Resolve(Guid id, Location visible) => Resolve(_order[id.ToString("N")], visible);

    private Location Resolve(long order, Location visible)
    {
        while (_next.TryGetValue(visible, out var next) && next.Sequence > order)
        {
            order = next.Sequence;
            visible = next.Current;
        }
        return visible;
    }

    internal Location? LaterPublication(Guid id, string path)
    {
        if (!_visible.TryGetValue(path, out var step) || step.Sequence <= _order[id.ToString("N")])
            return null;
        var current = Resolve(step.Sequence, step.Current);
        return current.Path == path ? current : null;
    }

    internal void Seal(List<string> stamps, ref long remaining, CancellationToken ct)
    {
        foreach (var (id, pair) in _moves)
        {
            ct.ThrowIfCancellationRequested();
            stamps.Add(PilotVerifiedMoveSnapshot.Seal(profile, id, pair, this, ref remaining, ct));
        }
    }
}
