namespace SimpleFile.Core;

internal sealed record TransferPlace(string Path, string Name, string Kind)
{
    public static TransferPlace[] Suggestions(ExplorerWorkspace workspace)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<TransferPlace> places = [];
        void Add(string? candidate, string? caption, string kind)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !System.IO.Path.IsPathFullyQualified(candidate)) return;
            try
            {
                var path = TransferDestinations.Folder(candidate);
                if (!seen.Add(path)) return;
                places.Add(new(path, string.IsNullOrWhiteSpace(caption) ? PathRules.Basename(path) : caption, kind));
            }
            catch (InvalidDataException) { }
        }
        foreach (var tab in workspace.OpenTabs().Where(tab => !tab.Current))
            Add(tab.Path, tab.Caption, tab.Pane == PaneId.Primary ? "Left tab" : "Right tab");
        foreach (var bookmark in workspace.Bookmarks) Add(bookmark.Path, bookmark.Name, "Bookmark");
        foreach (var path in workspace.RecentPaths) Add(path, null, "Recent");
        foreach (var drive in workspace.Drives) Add(drive.Path, drive.Name, "Drive");
        return [.. places];
    }

    internal bool Matches(string[] terms) => terms.All(word => Name.Contains(word, StringComparison.OrdinalIgnoreCase)
        || Path.Contains(word, StringComparison.OrdinalIgnoreCase) || Kind.Contains(word, StringComparison.OrdinalIgnoreCase));
}

internal sealed record TransferTarget(string Path, string Resolved, string Identity)
{
    internal static Task<TransferTarget> InspectAsync(string folder, CancellationToken token) =>
        PathProbe.Shared.ReadAsync(folder, () => FileRevision.CheckTransferFolder(folder), TimeSpan.FromSeconds(6), token);

    internal async Task RequireCurrentAsync(CancellationToken token)
    {
        if (await InspectAsync(Path, token).ConfigureAwait(false) != this)
            throw new IOException($"A destination changed. Choose the folder again. {Path}");
    }

    internal string Volume
    {
        get
        {
            var root = System.IO.Path.GetPathRoot(Resolved) ?? Resolved;
            var split = Identity.IndexOf('.');
            if (split <= 0 || Identity.StartsWith("0.", StringComparison.Ordinal)) return root;
            // Servers can reuse volume serials, including across shares.
            return root.StartsWith(@"\\", StringComparison.Ordinal) ? root + "|" + Identity[..split] : Identity[..split];
        }
    }
}

/// <summary>One source selection can fan out to independent copy jobs. A move always has a single destination.</summary>
internal sealed class TransferDestinations
{
    internal const int Maximum = 16;
    private readonly HashSet<string> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _parents = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TransferTarget> _targets = [];
    public IReadOnlyList<TransferTarget> Targets => _targets;
    public string[] Sources { get; }

    internal TransferDestinations(IEnumerable<string> selection)
    {
        Sources = ClipboardFiles.Parse(selection);
        if (Sources.Length == 0) throw new InvalidDataException("Select files or folders first.");
        foreach (var path in Sources)
        {
            _sources.Add(path);
            if (Path.GetDirectoryName(path) is { } parent) _parents.Add(parent);
        }
    }

    internal static string Folder(string input)
    {
        var path = input.Trim();
        if (path.Length > 1 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new InvalidDataException("Choose a full folder path on a drive or share.");
        // The folder may itself be a drive root. Validate every component
        // with the same ordinary-path rules used by file-list paste.
        var probe = FileCollection.OrdinaryPath(path.TrimEnd('\\', '/') + @"\x");
        return Path.GetDirectoryName(probe) ?? throw new InvalidDataException("Choose a folder.");
    }

    internal bool IsSourceFolder(string folder) => _parents.Contains(folder) || _sources.Contains(folder);

    internal void Validate(string folder, bool move) => Validate(folder, move, _targets);

    private void Validate(string folder, bool move, List<TransferTarget> previous)
    {
        if (move && previous.Count > 0) throw new InvalidDataException("A move can have only one destination.");
        if (previous.Count >= Maximum) throw new InvalidDataException($"Choose up to {Maximum} destinations per batch.");
        if (_parents.Contains(folder)) throw new InvalidDataException("Some selected items are already in this folder.");
        for (string? parent = folder; parent is not null; parent = Path.GetDirectoryName(parent))
            if (_sources.Contains(parent)) throw new InvalidDataException("Choose a location outside the selected items.");
        foreach (var target in previous)
            if (Overlap(target.Path, folder) || Overlap(target.Resolved, folder))
                throw new InvalidDataException("Choose different destinations without placing one inside another.");
    }

    private static bool Overlap(string a, string b) => PathRules.PathContains(a, b) || PathRules.PathContains(b, a);

    internal async Task<TransferTarget> AddAsync(string input, bool move, CancellationToken token)
    {
        var folder = Folder(input);
        Validate(folder, move);
        var target = await TransferTarget.InspectAsync(folder, token);
        token.ThrowIfCancellationRequested();
        Accept(target, move, _targets);
        return target;
    }

    private void Accept(TransferTarget target, bool move, List<TransferTarget> previous)
    {
        Validate(target.Path, move, previous);
        Validate(target.Resolved, move, previous);
        if (target.Identity.Length > 0 && previous.Any(item => item.Identity == target.Identity))
            throw new InvalidDataException("Another path already points at this folder.");
        previous.Add(target);
    }

    // Validate the whole group before probing a disk. Leave the current selection
    // unchanged on a missing drive, replacement folder, overlap or cancellation.
    internal async Task<TransferTarget[]> AddListAsync(DestinationList list, bool move, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var additions = list.Checked().Folders.ToArray();
        var current = _targets.ToArray();
        var combined = current.ToList();
        foreach (var item in additions) Accept(item, move, combined);
        await Task.WhenAll(additions.Select(target => target.RequireCurrentAsync(token)));
        token.ThrowIfCancellationRequested();
        if (!_targets.SequenceEqual(current)) throw new InvalidOperationException("The destinations changed. Add the list again.");
        _targets.AddRange(additions);
        return additions;
    }

    internal void Remove(TransferTarget target) => _targets.Remove(target);

    internal async Task<string[]> ConfirmAsync(bool move, CancellationToken token)
    {
        if (_targets.Count == 0 || move && _targets.Count != 1)
            throw new InvalidDataException(move ? "Choose exactly one destination for a move." : "Add a destination first.");
        var targets = _targets.ToArray();
        await Task.WhenAll(targets.Select(target => target.RequireCurrentAsync(token))).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return Array.ConvertAll(targets, target => target.Path);
    }
}

internal static partial class FileRevision
{
    internal static TransferTarget CheckTransferFolder(string folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (!NativePath.IsDirectoryNoFollow(folder)) throw new IOException("Choose an existing folder.");
            return new(folder, folder, "");
        }
        var path = NativePath.Win32Path(folder) ?? throw new IOException("Choose an ordinary folder.");
        using var handle = CreateFileW(path, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)
            || ((FileAttributes)info.Attributes & FileAttributes.Directory) == 0)
            throw new IOException($"Cannot open this destination. Choose an existing folder. {folder}");
        if (((FileAttributes)info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Choose the target folder directly instead of a link or mount point.");
        var actual = SyncPaths.ResolvedPath(handle);
        var full = string.IsNullOrWhiteSpace(actual) ? folder : TransferDestinations.Folder(actual);
        var parts = Read(handle, info).Split('.');
        var identity = parts.Length == 6 ? string.Join('.', parts, 0, 4) : "";
        return new(folder, full, identity);
    }
}
