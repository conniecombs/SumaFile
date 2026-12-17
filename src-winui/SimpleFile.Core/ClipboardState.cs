namespace SimpleFile.Core;

public enum ClipboardOperation
{
    Copy,
    Cut,
}

public sealed class ClipboardState
{
    public ClipboardOperation Operation { get; private set; }
    public string[] SourcePaths { get; private set; } = [];
    public bool HasItems => SourcePaths.Length > 0;

    /// <summary>
    /// Which copied items are folders, in the order of <see cref="SourcePaths"/>, when SumaFile copied them from its own
    /// rows; null when it is not known (a cut, or items copied in another program). Paste as goes by it.
    /// </summary>
    public IReadOnlyList<bool>? SourceIsFolder { get; private set; }

    /// <summary>
    /// Identifies the export of this state to the system clipboard. When the system clipboard
    /// no longer carries this stamp, another application has replaced its contents and the
    /// internal state must not shadow it.
    /// </summary>
    public string Stamp { get; private set; } = "";

    /// <summary>
    /// True when <see cref="Stamp"/> was written to the Windows clipboard; false when the
    /// clipboard holds an in-app-only selection (such as Clipboard History or a failed OS export).
    /// </summary>
    public bool IsSystemSynced { get; private set; } = true;
    private uint? _localSequence;

    public void SetCopy(string[] paths, bool systemSynced = true, IReadOnlyList<bool>? folders = null)
    {
        Operation = ClipboardOperation.Copy;
        SourcePaths = paths;
        SourceIsFolder = folders is not null && folders.Count == paths.Length ? [.. folders] : null;
        Stamp = Guid.NewGuid().ToString("N");
        IsSystemSynced = systemSynced;
        _localSequence = null;
    }

    public void SetCut(string[] paths, bool systemSynced = true)
    {
        Operation = ClipboardOperation.Cut;
        SourcePaths = paths;
        SourceIsFolder = null;
        Stamp = Guid.NewGuid().ToString("N");
        IsSystemSynced = systemSynced;
        _localSequence = null;
    }

    // A failed or pending export stays useful until the user copies something else.
    public void MarkLocalOnly(uint? sequence = null)
    {
        IsSystemSynced = false;
        _localSequence = sequence;
    }

    /// <summary>
    /// Drops the internal items when the system clipboard stamp is missing or belongs to a
    /// different export, so a later copy in another application wins.
    /// </summary>
    public void ReconcileWith(string? systemClipboardStamp, uint? sequence = null)
    {
        if (!HasItems) return;
        if (!IsSystemSynced)
        {
            if (_localSequence.HasValue && sequence.HasValue && sequence != _localSequence) Clear();
            return;
        }

        if (!string.Equals(systemClipboardStamp, Stamp, StringComparison.Ordinal))
        {
            Clear();
        }
    }

    public void Clear()
    {
        SourcePaths = [];
        SourceIsFolder = null;
        IsSystemSynced = true;
        Stamp = "";
        _localSequence = null;
    }
}
