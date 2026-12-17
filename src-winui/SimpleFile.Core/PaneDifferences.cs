using SimpleFile.Ipc;

namespace SimpleFile.Core;

public enum PaneDifference { None, OnlyHere, Type, Link, Size, Time, Ambiguous }

/// <summary>Compares listing metadata only. A missing page cannot imply a missing file.</summary>
public sealed class PaneDifferences
{
    private readonly Dictionary<string, FileEntry?> _names = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _complete;

    public PaneDifferences(IEnumerable<FileEntry> peer, bool complete)
    {
        _complete = complete;
        foreach (var entry in peer)
            if (!_names.TryAdd(entry.Name, entry)) _names[entry.Name] = null;
    }

    public PaneDifference For(FileEntry row)
    {
        if (!_names.TryGetValue(row.Name, out var peer)) return _complete ? PaneDifference.OnlyHere : PaneDifference.None;
        if (peer is null) return PaneDifference.Ambiguous;
        if (row.IsDir != peer.IsDir || row.IsSymlink != peer.IsSymlink || row.LinkKind != peer.LinkKind)
            return PaneDifference.Type;
        if (row.IsSymlink || row.LinkKind is not null)
            return row.SymlinkTarget != peer.SymlinkTarget ? PaneDifference.Link : PaneDifference.None;
        if (row.IsDir) return PaneDifference.None;
        if (row.Size != peer.Size) return PaneDifference.Size;
        if (row.Modified.Length > 0 && peer.Modified.Length > 0 && row.Modified != peer.Modified)
            return PaneDifference.Time;
        return PaneDifference.None;
    }
}
