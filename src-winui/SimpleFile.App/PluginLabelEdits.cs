using SimpleFile.Core;
using SimpleFile.Ipc;
using SimpleFile.PluginSdk;

namespace SimpleFile.App;

/// <summary>Host-side boundary between the plugin selection and the normal label editor's undoable write.</summary>
internal sealed class PluginLabelEdits(Func<ExplorerWorkspace?> current, Func<IReadOnlyList<string>> selected)
{
    private ExplorerWorkspace Workspace => current()
        ?? throw new InvalidOperationException("SumaFile's workspace is not ready.");

    public async Task<PluginLabel[]> ListAsync(CancellationToken ct)
    {
        var workspace = Workspace;
        await workspace.RefreshLabelsAsync(ct);
        if (Workspace != workspace) throw new InvalidOperationException("The workspace changed.");
        return workspace.AllTags.Select(tag => new PluginLabel(tag.Id, tag.Name)).ToArray();
    }

    // Copy all caller-owned arrays before handing work to the dispatcher.
    public static PluginLabelAddition[] Snapshot(PluginLabelAddition[] additions)
    {
        ArgumentNullException.ThrowIfNull(additions);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var copy = new PluginLabelAddition[additions.Length];
        for (int i = 0; i < additions.Length; i++)
        {
            var item = additions[i];
            if (item is null || string.IsNullOrWhiteSpace(item.Path) || !paths.Add(item.Path)
                || item.Labels is not { Length: > 0 })
                throw new ArgumentException("Specify each file once with at least one label.", nameof(additions));
            copy[i] = item with { Labels = [.. item.Labels] };
        }
        return copy;
    }

    internal sealed record Folder(string Root, bool Recursive, Func<bool> IsCurrent)
    {
        public bool Includes(string path)
        {
            var prefix = Path.EndsInDirectorySeparator(Root) ? Root : Root + Path.DirectorySeparatorChar;
            // Ordinal avoids crossing into a differently cased sibling on case-sensitive Windows directories.
            return path.StartsWith(prefix, StringComparison.Ordinal) && path.Length > prefix.Length &&
                (Recursive || !path.AsSpan(prefix.Length).Contains(Path.DirectorySeparatorChar));
        }
    }

    public async Task<int> AddAsync(PluginLabelAddition[] request, CancellationToken ct, Folder? folder = null)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Length == 0) return 0;
        var workspace = Workspace;
        CheckSelection();
        await Task.Run(() =>
        {
            foreach (var item in request)
            {
                ct.ThrowIfCancellationRequested();
                RequireLocalFile(item.Path);
            }
        }, ct);
        await workspace.RefreshLabelsAsync(ct);
        var definitions = workspace.AllTags.ToDictionary(tag => tag.Id, tag => tag.Name);
        var assignments = workspace.FileTags;
        var changes = new List<LabelChange>();
        foreach (var item in request)
        {
            ct.ThrowIfCancellationRequested();
            var ids = new HashSet<long>();
            foreach (var label in item.Labels)
            {
                if (label is null || !ids.Add(label.Id) ||
                    !definitions.TryGetValue(label.Id, out var name) || name != label.Name)
                    throw new InvalidOperationException("A label changed, is missing or was supplied twice. Review the labels again.");
            }
            var file = new LabelSelection([item.Path], assignments, ct);
            changes.AddRange(file.Changes(LabelAction.Add, ids));
        }
        // Read the live selection again just before submitting the transaction.
        CheckSelection();
        await workspace.ApplyLabelChangesAsync([.. changes], ct);
        return changes.Sum(group => group.Paths.Length);

        void CheckSelection()
        {
            if (Workspace != workspace || PathRules.IsRecycleBinPath(workspace.Active.Path))
                throw new InvalidOperationException("Select files in the current workspace outside the Recycle Bin.");
            if (folder != null)
            {
                if (!folder.IsCurrent() || request.Any(item => !folder.Includes(item.Path)))
                    throw new InvalidOperationException("The approved folder changed. Open it and resume the run.");
                return;
            }
            var allowed = selected().ToHashSet(StringComparer.Ordinal);
            if (request.Any(item => !allowed.Contains(item.Path)))
                throw new InvalidOperationException("The selection changed. Select the files and try again.");
        }
    }

    private static void RequireLocalFile(string path)
    {
        // Reject provider paths, shares, alternate streams, placeholders and links (including parent junctions).
        const FileAttributes recall = (FileAttributes)(0x40000 | 0x400000);
        if (path.Length < 4 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || Path.GetFullPath(path) != path || !SyncPaths.ValidPart(Path.GetFileName(path))
            || NetworkPaths.Shared.IsNetwork(path) || !SyncPaths.CheckParents(path[..3], path)
            || (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Offline |
                FileAttributes.ReparsePoint | recall)) != 0)
            throw new IOException("Select ordinary local files outside archives and cloud placeholders.");
    }
}
