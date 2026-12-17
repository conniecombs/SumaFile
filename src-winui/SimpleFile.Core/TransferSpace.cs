using SimpleFile.Ipc;
using static SimpleFile.Core.TransferProgressFormatter;

namespace SimpleFile.Core;

/// <summary>Logical bytes are exact for the files read. Disk space is an estimate,
/// rounded separately for each file. A replacement can coexist with the original
/// during staging and after the original goes to the Recycle Bin.</summary>
internal readonly record struct TransferSpace(ulong Bytes, ulong Space, ulong? Free, ulong? Unit, bool Complete)
{
    public bool Tight => Free is { } limit && Space > limit;

    private static ulong Plus(ulong a, ulong b) => ulong.MaxValue - a < b ? ulong.MaxValue : a + b;

    private TransferSpace Add(ulong bytes, ulong space) => this with
    {
        Bytes = Plus(Bytes, bytes),
        Space = Plus(Space, Math.Max(bytes, space)),
    };

    internal static TransferSpace From(TransferPreflight result) =>
        new(result.NeededBytes, Math.Max(result.NeededBytes, result.NeededSpace),
            result.FreeBytes, result.AllocationUnit, result.Complete);

    internal static TransferSpace Compare(TransferComparison comparison, bool differences)
    {
        var counts = comparison.Total;
        var included = counts.Missing;
        var sum = new TransferSpace(included.Bytes, Math.Max(included.Space, included.Bytes),
            comparison.FreeBytes, comparison.AllocationUnit, counts.Unreadable.Folders == 0);
        if (differences)
            sum = sum.Add(counts.DifferentSize.Bytes, counts.DifferentSize.Space)
                .Add(counts.OtherTime.Bytes, counts.OtherTime.Space);
        return sum;
    }

    private static bool Writes(string action) => TransferConflictActions.MayReplace(action) ||
        string.Equals(action, TransferConflictActions.KeepBoth, StringComparison.OrdinalIgnoreCase);

    internal static TransferSpace WithChoices(TransferPreflight check, IReadOnlyList<string> sources,
        string action, IReadOnlyDictionary<string, string> choices)
    {
        var sum = From(check);
        if (choices.Count == 0)
            return Writes(action) ? sum.Add(check.TakenBytes, check.TakenSpace) : sum;

        ulong grouped = 0;
        foreach (var group in check.Occupied)
        {
            if ((uint)group.Source >= (uint)sources.Count) continue;
            grouped = Plus(grouped, group.Bytes);
            var name = PathRules.Basename(sources[group.Source]);
            if (Writes(choices.GetValueOrDefault(name, action))) sum = sum.Add(group.Bytes, group.Space);
        }
        if (grouped < check.TakenBytes)
        {
            // Older services and very large selections may not attribute all
            // names to roots. Never silently charge a confirmed Skip.
            if (Writes(action) && choices.Values.All(Writes))
                return From(check).Add(check.TakenBytes, check.TakenSpace);
            sum = sum with { Complete = false };
        }
        return sum;
    }

    // On one volume all of these independent jobs compete for free space.
    // Do not count a quota twice. Use the smallest measured value on this volume.
    internal static TransferSpace Together(IEnumerable<TransferSpace> estimates)
    {
        var total = new TransferSpace(0, 0, null, null, true);
        foreach (var part in estimates)
        {
            total = total.Add(part.Bytes, part.Space) with
            {
                Complete = total.Complete && part.Complete,
                Free = part.Free is { } free ? Math.Min(total.Free ?? free, free) : total.Free,
            };
        }
        return total;
    }

    public string Summary()
    {
        var prefix = Complete ? "" : "Counted so far · ";
        var size = FormatBytes(Space);
        if (Free is not { } free) return $"{prefix}{size} estimated · Free space unknown";
        return Tight ? $"{prefix}{size} estimated · {FormatBytes(Space - free)} short"
            : $"{prefix}{size} estimated · {FormatBytes(free - Space)} left";
    }

    public string Warning(string destination)
    {
        var amount = Complete ? "these files" : "the files counted so far";
        var unit = Unit is > 1 && Space > Bytes
            ? $" This estimate rounds each file to {FormatBytes(Unit.Value)} allocation units." : "";
        return $"There may be too little room in {destination}. Storing {amount} could take {FormatBytes(Space)}. " +
            $"Only {FormatBytes(Free ?? 0)} is free, about {FormatBytes(Space - Math.Min(Space, Free ?? 0))} short.{unit}";
    }

    internal static RetryFile[] Remaining(IReadOnlyList<TransferItemRequest> items, IReadOnlyList<TransferKept> kept)
    {
        // A Keep both checkpoint may refer to a different final name. Only a
        // matching pair earns credit, and this estimate grants no reuse rights.
        var saved = new Dictionary<(string, string), ulong>();
        foreach (var file in kept) saved[(file.Source, file.Destination)] = file.Bytes;
        var rows = new List<RetryFile>(Math.Min(4096, items.Count));
        var chars = 0;
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Source) || item.Action == TransferConflictActions.Skip) continue;
            if (rows.Count == 4096 || chars + item.Source.Length > 1_000_000) break;
            chars += item.Source.Length;
            rows.Add(new RetryFile
            {
                Source = item.Source,
                Saved = saved.GetValueOrDefault((item.Source, item.Destination)),
            });
        }
        return [.. rows];
    }
}
