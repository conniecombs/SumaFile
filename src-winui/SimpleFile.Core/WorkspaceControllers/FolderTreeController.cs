using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>An anchored sidebar tree. A late reply cannot replace a newer root or reopen a collapsed branch.</summary>
internal sealed class FolderTreeController
{
    private readonly object _gate = new();
    private readonly HashSet<string> _expanded = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _pending = new(StringComparer.Ordinal);
    private TreeNode? _root;
    private List<FolderTreeItem> _rows = [];
    private string? _message;

    public List<FolderTreeItem> Rows { get { lock (_gate) return _rows; } }
    public string? Root { get { lock (_gate) return _root?.Path; } }
    public string? Message { get { lock (_gate) return _message; } }
    public bool Busy { get { lock (_gate) return _pending.Count > 0; } }

    public bool IsExpanded(string path)
    {
        lock (_gate) return _expanded.Contains(path);
    }

    private TreeNode? Find(string path)
    {
        if (_root is null) return null;
        var nodes = new Stack<TreeNode>();
        nodes.Push(_root);
        while (nodes.TryPop(out var node))
        {
            if (node.Path == path) return node;
            if (PathRules.PathContains(node.Path, path))
                foreach (var child in node.Children) nodes.Push(child);
        }
        return null;
    }

    private void CancelReads(string? parent = null)
    {
        foreach (var (path, cts) in _pending.ToArray())
        {
            if (parent is not null && !PathRules.PathContains(parent, path)) continue;
            _pending.Remove(path);
            _ = cts.CancelAsync();
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            CancelReads();
            _expanded.Clear();
            _root = null;
            _rows = [];
            _message = null;
        }
    }

    private void Publish()
    {
        _rows = _root is null ? [] : FolderTree.Flatten([_root], _expanded);
    }

    public void ToggleExpanded(ExplorerWorkspace workspace, string path)
    {
        lock (_gate)
        {
            if (Find(path) is not { HasChildren: true }) return;
            if (!_expanded.Add(path))
            {
                _expanded.Remove(path);
                CancelReads(path);
            }
            _message = null;
            Publish();
        }
        workspace.NotifyChanged();
    }

    public Task ReadAsync(ExplorerWorkspace workspace, string path, bool root, CancellationToken ct)
    {
        if (workspace.FileOps is not { } ops) return Task.CompletedTask;
        return ReadAsync(ops.ListSubdirectoriesAsync, path, root, workspace.NotifyChanged, ct);
    }

    internal async Task ReadAsync(Func<string, CancellationToken, Task<TreeNode[]>> list, string path, bool root,
        Action changed, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(path)) return;
        ct.ThrowIfCancellationRequested();
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        TreeNode target;
        lock (_gate)
        {
            if (root)
            {
                CancelReads();
                if (_root?.Path != path)
                {
                    // Keep any loaded subtree when stepping up to its parent.
                    var retain = _root is not null && PathRules.GetParentPath(_root.Path) == path;
                    if (!retain) _expanded.Clear();
                    _root = new TreeNode { Name = PathRules.Basename(path), Path = path,
                        HasChildren = true, Children = retain ? [_root!] : [] };
                }
                target = _root;
                _expanded.Add(path);
            }
            else
            {
                if (!_expanded.Contains(path) || Find(path) is not { } node) return;
                target = node;
                CancelReads(path);
            }

            _pending[path] = pending;
            _message = null;
            Publish();
        }
        changed();

        TreeNode[]? children = null;
        string? error = null;
        try
        {
            children = await list(path, pending.Token).WaitAsync(TimeSpan.FromSeconds(12), pending.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
        catch (TimeoutException)
        {
            await pending.CancelAsync().ConfigureAwait(false);
            error = $"No response from {target.Name}. Refresh to retry.";
        }
        catch (Exception ex)
        {
            error = $"Couldn’t read {target.Name}. {ex.Message}";
        }

        lock (_gate)
        {
            if (_pending.GetValueOrDefault(path) != pending) return;
            _pending.Remove(path);
            if (children is not null && !pending.IsCancellationRequested && ReferenceEquals(Find(path), target))
            {
                var retained = new Dictionary<string, TreeNode>(StringComparer.Ordinal);
                foreach (var child in target.Children)
                    if (child.Children.Count != 0) retained[child.Path] = child;

                foreach (var child in children)
                {
                    if (child.HasChildren && retained.TryGetValue(child.Path, out var existing))
                        child.Children = existing.Children;
                    if (!child.HasChildren) _expanded.Remove(child.Path);
                }
                target.Children = [.. children];
                target.HasChildren = children.Length > 0;
                if (!target.HasChildren) _expanded.Remove(path);
                if (root && children.Length == 0) _message = "No subfolders";
            }
            else
            {
                if (target.Children.Count == 0) _expanded.Remove(path);
                _message = error;
            }
            Publish();
        }
        changed();
    }
}
