using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>
/// The duplicate checker's options as the window shows them, saved between scans under <see cref="SettingKey"/>.
/// The folders to scan are not saved: they are the pane's folder and the ones added for this scan.
/// </summary>
public sealed class DuplicateCheckerOptions
{
    public const string SettingKey = "duplicateChecker.options";
    public const double MaxQuickCheckKb = 16 * 1024;
    public const double MaxWindowSize = 4000;

    /// <summary>The kinds of file the window offers by name, and their extensions.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> FileTypePresets = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["photos"] = ["jpg", "jpeg", "png", "gif", "bmp", "tif", "tiff", "webp", "heic", "heif", "avif", "raw", "cr2", "cr3", "nef", "arw", "dng", "orf", "rw2"],
        ["videos"] = ["mp4", "m4v", "mov", "avi", "mkv", "wmv", "webm", "mpg", "mpeg", "m2ts", "mts", "3gp"],
        ["music"] = ["mp3", "flac", "wav", "m4a", "aac", "ogg", "opus", "wma", "aiff", "alac"],
        ["documents"] = ["pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "odt", "ods", "odp", "txt", "rtf", "md", "csv"],
        ["archives"] = ["zip", "7z", "rar", "tar", "gz", "bz2", "xz", "iso"],
    };

    private static readonly string[] MatchByValues = ["content", "size_and_name", "name"];
    private static readonly string[] NetworkModeValues = ["auto", "on", "off"];
    private static readonly string[] ActionValues = ["recycle", "move", "delete", "hardlink"];
    private static readonly string[] SortValues = ["reclaimable", "size", "copies", "name", "folder"];
    private static readonly string[] FileTypeValues = ["all", "photos", "videos", "music", "documents", "archives", "custom"];
    private const string NetworkSkipPatterns = "@eaDir; #recycle; .@__thumb";

    public double MinSizeKb { get; set; } = 1;
    public bool IncludeEmpty { get; set; }
    /// <summary>The largest size, in MB; 0 for none.</summary>
    public double MaxSizeMb { get; set; }
    public bool LimitDepth { get; set; }
    public int MaxDepth { get; set; } = 4;
    public string SkipPatterns { get; set; } = "";
    /// <summary><c>all</c>, a key of <see cref="FileTypePresets"/>, or <c>custom</c> for <see cref="CustomExtensions"/>.</summary>
    public string FileTypes { get; set; } = "all";
    public string CustomExtensions { get; set; } = "";
    public string SkipExtensions { get; set; } = "";
    public bool SkipHidden { get; set; }
    public bool FollowLinks { get; set; }
    public bool AcrossFoldersOnly { get; set; }
    /// <summary><c>content</c>, <c>size_and_name</c> or <c>name</c>.</summary>
    public string MatchBy { get; set; } = "content";
    /// <summary>The kilobytes read at each end of a file for the quick look.</summary>
    public double QuickCheckKb { get; set; } = 64;
    /// <summary><c>auto</c>, <c>on</c> or <c>off</c>.</summary>
    public string NetworkMode { get; set; } = "auto";
    public bool UseCache { get; set; } = true;
    /// <summary>Folders nothing is ever selected in.</summary>
    public List<string> ProtectedFolders { get; set; } = [];
    /// <summary>What the results' action button does: <c>recycle</c>, <c>move</c>, <c>delete</c> or <c>hardlink</c>.</summary>
    public string Action { get; set; } = "recycle";
    /// <summary>How the results are sorted: <c>reclaimable</c>, <c>size</c>, <c>copies</c>, <c>name</c> or <c>folder</c>.</summary>
    public string Sort { get; set; } = "reclaimable";
    /// <summary>The window's size, in layout units, when it was last closed; 0 when it never was.</summary>
    public double WindowWidth { get; set; }
    public double WindowHeight { get; set; }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// The saved options, or the defaults: those of a network folder, which skip a NAS's own folders and small
    /// files, when <paramref name="isNetwork"/> and nothing was saved. A value out of range is put back in it.
    /// </summary>
    public static DuplicateCheckerOptions Parse(string? json, bool isNetwork)
    {
        DuplicateCheckerOptions? read = null;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                read = JsonSerializer.Deserialize<DuplicateCheckerOptions>(json, Json);
            }
            catch (JsonException)
            {
            }
            catch (NotSupportedException)
            {
            }
        }

        var options = read ?? (isNetwork
            ? new DuplicateCheckerOptions { MinSizeKb = 64, SkipPatterns = NetworkSkipPatterns }
            : new DuplicateCheckerOptions());
        options.Normalize();
        return options;
    }

    private void Normalize()
    {
        static double Finite(double value, double fallback) => double.IsFinite(value) ? value : fallback;
        MinSizeKb = Math.Max(0, Finite(MinSizeKb, 1));
        MaxSizeMb = Math.Max(0, Finite(MaxSizeMb, 0));
        MaxDepth = Math.Max(0, MaxDepth);
        QuickCheckKb = Math.Clamp(Finite(QuickCheckKb, 64), 4, MaxQuickCheckKb);
        WindowWidth = Math.Clamp(Finite(WindowWidth, 0), 0, MaxWindowSize);
        WindowHeight = Math.Clamp(Finite(WindowHeight, 0), 0, MaxWindowSize);
        SkipPatterns ??= "";
        CustomExtensions ??= "";
        SkipExtensions ??= "";
        ProtectedFolders = [.. (ProtectedFolders ?? []).Where(folder => !string.IsNullOrWhiteSpace(folder)).Distinct(StringComparer.OrdinalIgnoreCase)];
        MatchBy = OneOf(MatchBy, MatchByValues);
        NetworkMode = OneOf(NetworkMode, NetworkModeValues);
        Action = OneOf(Action, ActionValues);
        Sort = OneOf(Sort, SortValues);
        FileTypes = OneOf(FileTypes, FileTypeValues);
    }

    private static string OneOf(string? value, string[] allowed) =>
        allowed.Contains(value, StringComparer.Ordinal) ? value! : allowed[0];

    /// <summary>What the file service is asked to scan.</summary>
    public DuplicateScanOptions ToScanOptions(IReadOnlyList<string> folders, bool isNetwork)
    {
        Normalize();
        var include = FileTypes switch
        {
            "all" => null,
            "custom" => List(CustomExtensions),
            _ => FileTypePresets[FileTypes],
        };
        var skip = List(SkipExtensions);
        var patterns = SkipPatterns.Split([';', ',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _ = isNetwork;
        return new DuplicateScanOptions
        {
            Directories = [.. folders],
            MinSize = IncludeEmpty ? 0 : (ulong)Math.Round(MinSizeKb * 1024),
            MaxSize = MaxSizeMb > 0 ? (ulong)Math.Round(MaxSizeMb * 1024 * 1024) : null,
            PartialHashBytes = (ulong)Math.Round(QuickCheckKb * 1024),
            MaxDepth = LimitDepth ? MaxDepth : null,
            ExcludePatterns = patterns.Length == 0 ? null : patterns,
            IncludeExtensions = include is { Length: > 0 } ? include : null,
            ExcludeExtensions = skip.Length == 0 ? null : skip,
            SkipHidden = SkipHidden,
            FollowLinks = FollowLinks,
            MatchBy = MatchBy,
            AcrossFoldersOnly = AcrossFoldersOnly,
            UseCache = UseCache,
            NetworkMode = NetworkMode switch { "on" => true, "off" => false, _ => null },
        };
    }

    /// <summary>Extensions from a list in any of the forms people write them: <c>jpg</c>, <c>.jpg</c>, <c>*.jpg</c>.</summary>
    private static string[] List(string text) =>
    [
        .. text.Split([';', ',', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(extension => extension.TrimStart('*').TrimStart('.').ToLowerInvariant())
            .Where(extension => extension.Length > 0)
            .Distinct(StringComparer.Ordinal),
    ];
}

/// <summary>Which copy of each group stays when a rule selects the others.</summary>
public enum DuplicateKeepRule
{
    Newest,
    Oldest,
    ShortestPath,
    /// <summary>The copies in a folder (or below it) stay; groups with none there are left as they are.</summary>
    InFolder,
}

/// <summary>How the results are ordered.</summary>
public enum DuplicateSort
{
    ReclaimableSpace,
    FileSize,
    Copies,
    Name,
    Folder,
}

public sealed class DuplicateFileItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private bool _canSelect;

    internal DuplicateFileItem(DuplicateCheckFile file, DuplicateGroupItem group, IReadOnlyList<string> roots)
    {
        Group = group;
        Path = file.Path;
        Name = string.IsNullOrEmpty(file.Name) ? PathRules.Basename(file.Path) : file.Name;
        Folder = PathRules.GetParentPath(file.Path) ?? "";
        Size = file.Size;
        Modified = file.Modified;
        ModifiedMs = file.ModifiedMs;
        Root = file.Root;
        RootPath = file.Root < roots.Count ? roots[(int)file.Root] : "";
        FromCache = file.FromCache;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public DuplicateGroupItem Group { get; }
    public string Path { get; }
    public string Name { get; }
    public string Folder { get; }
    public ulong Size { get; }
    public string Modified { get; }
    public ulong ModifiedMs { get; }
    public uint Root { get; }
    public string RootPath { get; }
    public bool FromCache { get; }
    public bool IsProtected { get; internal set; }

    public string SizeAndDate => $"{EntryPresentation.FormatCompactFileSize(Size)} · modified {Modified}";

    public bool IsSelected
    {
        get => _isSelected;
        internal set => Set(ref _isSelected, value, nameof(IsSelected));
    }

    /// <summary>Whether ticking it would be taken: not protected, and not the last copy of its group left.</summary>
    public bool CanSelect
    {
        get => _canSelect;
        internal set => Set(ref _canSelect, value, nameof(CanSelect));
    }

    private void Set(ref bool field, bool value, string name)
    {
        if (field == value)
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed class DuplicateGroupItem : INotifyPropertyChanged
{
    internal DuplicateGroupItem(DuplicateCheckGroup group, int number)
    {
        Id = group.Id;
        Hash = group.Hash;
        Size = group.Size;
        WastedBytes = group.WastedBytes;
        Confirmed = group.Confirmed;
        Number = number;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; }
    public string Hash { get; }
    public ulong Size { get; }
    public ulong WastedBytes { get; }
    public bool Confirmed { get; }
    /// <summary>Its place among the scan's groups, from 1: what the CSV calls it.</summary>
    public int Number { get; }
    public List<DuplicateFileItem> Files { get; } = [];

    public int SelectedCount => Files.Count(file => file.IsSelected);

    public string HeaderText =>
        $"{Files.Count} copies · {EntryPresentation.FormatCompactFileSize(Size)} each · {EntryPresentation.FormatCompactFileSize(WastedBytes)} can be freed"
        + (Confirmed ? "" : " · matched by name, not compared");

    internal void Changed() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SelectedCount)));
}

/// <summary>
/// The groups of a scan and what is selected in them. One copy of every group always stays: a tick that would
/// select the last one is refused, and every rule leaves one. Nothing in a protected folder is selected, and nothing
/// in a group matched by name, which no action is taken on.
/// </summary>
public sealed class DuplicateResults
{
    private int _selectedCount;
    private ulong _selectedBytes;
    private List<string> _protected = [];

    public DuplicateResults(DuplicateCheckResult result, IEnumerable<string> protectedFolders)
    {
        ArgumentNullException.ThrowIfNull(result);
        Roots = [.. result.Roots];
        CanAct = string.Equals(result.MatchBy, "content", StringComparison.Ordinal) || string.IsNullOrEmpty(result.MatchBy);
        var number = 0;
        foreach (var source in result.Groups)
        {
            var group = new DuplicateGroupItem(source, ++number);
            group.Files.AddRange(source.Files.Select(file => new DuplicateFileItem(file, group, Roots)));
            Groups.Add(group);
        }

        FileCount = Groups.Sum(group => group.Files.Count);
        ReclaimableBytes = Groups.Aggregate(0UL, (sum, group) => sum + group.WastedBytes);
        SetProtectedFolders(protectedFolders);
    }

    /// <summary>Raised when what is selected changed.</summary>
    public event EventHandler? SelectionChanged;

    public List<DuplicateGroupItem> Groups { get; } = [];
    public IReadOnlyList<string> Roots { get; }
    /// <summary>Whether actions may be taken: the files were compared by content.</summary>
    public bool CanAct { get; }
    public int GroupCount => Groups.Count;
    public int FileCount { get; }
    public ulong ReclaimableBytes { get; }
    public int SelectedCount => _selectedCount;
    public ulong SelectedBytes => _selectedBytes;
    public IReadOnlyList<string> ProtectedFolders => _protected;

    /// <summary>Ticks or clears one file; false when a tick is refused.</summary>
    public bool SetSelected(DuplicateFileItem file, bool selected)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (selected && !Selectable(file))
        {
            return false;
        }

        Mark(file, selected);
        Refresh(file.Group);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Selects, in every group, the copies the rule does not keep; the rule's copies and protected ones stay. Returns
    /// how many groups it changed.
    /// </summary>
    public int Keep(DuplicateKeepRule rule, string? folder = null, DuplicateGroupItem? only = null)
    {
        if (!CanAct)
        {
            return 0;
        }

        var changed = 0;
        foreach (var group in only is null ? Groups : [only])
        {
            var keep = rule switch
            {
                DuplicateKeepRule.Newest => [group.Files.OrderByDescending(file => file.ModifiedMs).First()],
                DuplicateKeepRule.Oldest => [group.Files.OrderBy(file => file.ModifiedMs).First()],
                DuplicateKeepRule.ShortestPath => [group.Files.OrderBy(file => file.Path.Length).First()],
                DuplicateKeepRule.InFolder when !string.IsNullOrWhiteSpace(folder) =>
                    group.Files.Where(file => PathRules.PathContains(folder, file.Path)).ToArray(),
                _ => Array.Empty<DuplicateFileItem>(),
            };
            if (keep.Length == 0)
            {
                continue;
            }

            foreach (var file in group.Files)
            {
                Mark(file, !keep.Contains(file) && !file.IsProtected);
            }

            Refresh(group);
            changed++;
        }

        SelectionChanged?.Invoke(this, EventArgs.Empty);
        return changed;
    }

    /// <summary>Selects every other copy of <paramref name="keep"/>'s group that is not protected.</summary>
    public void KeepOnly(DuplicateFileItem keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        if (!CanAct || !keep.Group.Confirmed)
        {
            return;
        }

        foreach (var file in keep.Group.Files)
        {
            Mark(file, !ReferenceEquals(file, keep) && !file.IsProtected);
        }

        Refresh(keep.Group);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Selects the files whose name or path matches <paramref name="pattern"/> (<c>*</c> and <c>?</c>, any case).
    /// Where that would be every copy of a group, the newest stays. Returns how many groups it changed.
    /// </summary>
    public int SelectMatching(string pattern)
    {
        if (!CanAct || string.IsNullOrWhiteSpace(pattern))
        {
            return 0;
        }

        var regex = new Regex(
            "^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
        var changed = 0;
        foreach (var group in Groups)
        {
            var matching = group.Files.Where(file => !file.IsProtected && (regex.IsMatch(file.Name) || regex.IsMatch(file.Path))).ToList();
            if (matching.Count == 0)
            {
                continue;
            }

            if (group.Files.All(file => file.IsSelected || matching.Contains(file)))
            {
                matching.Remove(group.Files.OrderByDescending(file => file.ModifiedMs).First());
            }

            foreach (var file in matching)
            {
                Mark(file, true);
            }

            Refresh(group);
            changed++;
        }

        SelectionChanged?.Invoke(this, EventArgs.Empty);
        return changed;
    }

    /// <summary>Clears the selection of one group, or of all.</summary>
    public void Clear(DuplicateGroupItem? only = null)
    {
        foreach (var group in only is null ? Groups : [only])
        {
            foreach (var file in group.Files)
            {
                Mark(file, false);
            }

            Refresh(group);
        }

        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The folders nothing is selected in; their files are taken out of the selection.</summary>
    public void SetProtectedFolders(IEnumerable<string> folders)
    {
        _protected = [.. folders.Where(folder => !string.IsNullOrWhiteSpace(folder)).Distinct(StringComparer.OrdinalIgnoreCase)];
        foreach (var group in Groups)
        {
            foreach (var file in group.Files)
            {
                file.IsProtected = _protected.Any(folder => PathRules.PathContains(folder, file.Path));
                if (file.IsProtected)
                {
                    Mark(file, false);
                }
            }

            Refresh(group);
        }

        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// What the list shows: each group whose name or folder has <paramref name="filter"/> in it, in the chosen
    /// order, followed by its files.
    /// </summary>
    public IReadOnlyList<object> Rows(DuplicateSort sort, string filter)
    {
        IEnumerable<DuplicateGroupItem> groups = Groups;
        if (!string.IsNullOrWhiteSpace(filter))
        {
            var text = filter.Trim();
            groups = groups.Where(group => group.Files.Any(file => file.Path.Contains(text, StringComparison.OrdinalIgnoreCase)));
        }

        IOrderedEnumerable<DuplicateGroupItem> ordered = sort switch
        {
            DuplicateSort.FileSize => groups.OrderByDescending(group => group.Size).ThenByDescending(group => group.WastedBytes),
            DuplicateSort.Copies => groups.OrderByDescending(group => group.Files.Count).ThenByDescending(group => group.WastedBytes),
            DuplicateSort.Name => groups.OrderBy(group => group.Files[0].Name, StringComparer.OrdinalIgnoreCase),
            DuplicateSort.Folder => groups.OrderBy(group => group.Files[0].Folder, StringComparer.OrdinalIgnoreCase),
            _ => groups.OrderByDescending(group => group.WastedBytes),
        };
        var rows = new List<object>();
        foreach (var group in ordered.ThenBy(group => group.Number))
        {
            rows.Add(group);
            rows.AddRange(group.Files);
        }

        return rows;
    }

    /// <summary>
    /// The scanned folders, then the folders that hold the most copies: the choices for "keep the copies in".
    /// </summary>
    public IReadOnlyList<string> FoldersByCount(int most)
    {
        var folders = new List<string>(Roots);
        folders.AddRange(Groups
            .SelectMany(group => group.Files)
            .GroupBy(file => file.Folder, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(byFolder => byFolder.Count())
            .ThenBy(byFolder => byFolder.Key, StringComparer.OrdinalIgnoreCase)
            .Select(byFolder => byFolder.Key)
            .Where(folder => !folders.Contains(folder, StringComparer.OrdinalIgnoreCase)));
        return [.. folders.Take(most)];
    }

    /// <summary>Every file of every group, for a spreadsheet: which group, its size, path and time, and whether it is selected.</summary>
    public string ToCsv()
    {
        var csv = new StringBuilder("Group,Size (bytes),Path,Modified,Selected\r\n");
        foreach (var group in Groups)
        {
            foreach (var file in group.Files)
            {
                csv.Append(group.Number.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(file.Size.ToString(CultureInfo.InvariantCulture)).Append(',')
                    .Append(Cell(file.Path)).Append(',')
                    .Append(Cell(file.Modified)).Append(',')
                    .Append(file.IsSelected ? "yes" : "no").Append("\r\n");
            }
        }

        return csv.ToString();
    }

    /// <summary>A CSV field: a value a spreadsheet would take for a formula is marked as text, and quoted when it must be.</summary>
    private static string Cell(string value) => DelimitedText.Field(value);

    /// <summary>
    /// The groups the file service's check passed, and for each of the others why it did not. A group the check
    /// gave no answer for did not pass.
    /// </summary>
    public static (List<DuplicateGroupToCheck> Passed, List<string> Reasons) Passing(
        IReadOnlyList<DuplicateGroupToCheck> groups,
        IReadOnlyList<DuplicateGroupCheck> checks)
    {
        var passed = new List<DuplicateGroupToCheck>();
        var reasons = new List<string>();
        for (var index = 0; index < groups.Count; index++)
        {
            var check = index < checks.Count ? checks[index] : null;
            if (check is { Ok: true })
            {
                passed.Add(groups[index]);
            }
            else
            {
                reasons.Add(check?.Reason ?? "it could not be checked");
            }
        }

        return (passed, reasons);
    }

    /// <summary>Keep only groups that still pass after the question, and only the exact names confirmed.</summary>
    internal static DuplicateGroupToCheck[] ConfirmedTargets(
        IReadOnlyList<DuplicateGroupToCheck> groups,
        IEnumerable<string> confirmed)
    {
        var permitted = confirmed.ToHashSet(StringComparer.Ordinal);
        return [.. groups.Where(group => group.ActOn.Count != 0 && group.ActOn.All(file => permitted.Contains(file.Path)))];
    }

    /// <summary>
    /// Include the selected files and potential keepers. A metadata-only screen is sufficient before a prompt.
    /// The service always rechecks content when removing files or creating hard links.
    /// </summary>
    public DuplicateGroupToCheck[] ToVerify(bool checkContent = true) =>
    [
        .. Groups.Where(group => group.Files.Any(file => file.IsSelected)).Select(group => new DuplicateGroupToCheck
        {
            Hash = group.Confirmed ? group.Hash : "",
            Keep = [.. group.Files.Where(file => !file.IsSelected).Select(file => AsScanned(file, checkContent))],
            ActOn = [.. group.Files.Where(file => file.IsSelected).Select(file => AsScanned(file, checkContent))],
        }),
    ];

    private static DuplicateFileAsScanned AsScanned(DuplicateFileItem file, bool checkContent) => new()
    {
        Path = file.Path,
        Size = file.Size,
        ModifiedMs = file.ModifiedMs,
        CheckContent = checkContent,
    };

    private bool Selectable(DuplicateFileItem file) =>
        CanAct && file.Group.Confirmed && !file.IsProtected && file.Group.Files.Count(other => !other.IsSelected && !ReferenceEquals(other, file)) > 0;

    private void Mark(DuplicateFileItem file, bool selected)
    {
        if (file.IsSelected == selected)
        {
            return;
        }

        file.IsSelected = selected;
        _selectedCount += selected ? 1 : -1;
        _selectedBytes = selected ? _selectedBytes + file.Size : _selectedBytes - file.Size;
    }

    private void Refresh(DuplicateGroupItem group)
    {
        foreach (var file in group.Files)
        {
            file.CanSelect = file.IsSelected || Selectable(file);
        }

        group.Changed();
    }
}
