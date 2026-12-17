using System.Text.Json;
using System.Text.Json.Serialization;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

[JsonConverter(typeof(JsonStringEnumConverter<DisplayEffect>))]
public enum DisplayEffect { Column, Blue, Green, Amber, Red, Bold }

[JsonConverter(typeof(JsonStringEnumConverter<RowSpacing>))]
public enum RowSpacing { Standard, Compact, Spacious }

/// <summary>Column IDs survive a change of label or position in the editor.</summary>
public sealed record DisplayRule(string Name, string Formula, DisplayEffect Effect = DisplayEffect.Column)
{
    public Guid Id { get; init; } = Guid.NewGuid();
    [JsonIgnore] public string ColumnId => $"calc-{Id:N}";

    public static bool IsColumn(string? id) => id is { Length: 37 } && id.StartsWith("calc-", StringComparison.Ordinal)
        && Guid.TryParseExact(id.AsSpan(5), "N", out var key) && key != Guid.Empty;

    public static IReadOnlyList<DisplayRule> Examples =>
    [
        new("Age (days)", "age"),
        new("Size (MiB)", "round(bytes / 1MiB, 2)"),
        new("Period", "date(modified, \"yyyy MMM\")"),
        new("Format", "if(isfolder, \"Folder\", upper(ext))"),
        new("Path length", "length(path)"),
        new("Updated today", "modified == today", DisplayEffect.Green),
        new("Large files", "!isfolder && size >= 1GiB", DisplayEffect.Amber),
        new("Empty files", "!isfolder && size == 0", DisplayEffect.Red),
        new("Pictures", "glob(name, \"*.jpg\") || ext == \"png\"", DisplayEffect.Blue),
        new("Links", "islink", DisplayEffect.Bold),
    ];
}

/// <summary>Shared immutable display definitions. Predicates use listing metadata only.</summary>
public sealed class DisplayRules
{
    public const string SettingsKey = "view.displayRules";
    public const int Maximum = 24;
    public static DisplayRules Empty { get; } = new([], RowSpacing.Standard);
    private sealed record Document(DisplayRule[] Rules, RowSpacing Spacing);
    private readonly Dictionary<string, FileExpression> _columns = new(StringComparer.Ordinal);
    private readonly List<(DisplayRule Rule, FileExpression Test)> _marks = [];

    public IReadOnlyList<DisplayRule> Rules { get; }
    [JsonIgnore] public bool HasHighlights => _marks.Count > 0;
    public RowSpacing Spacing { get; }
    public int RowHeight(int iconSize) => Spacing switch
    {
        RowSpacing.Compact => Math.Max(22, iconSize + 4),
        RowSpacing.Spacious => Math.Max(36, iconSize + 16),
        _ => Math.Max(28, iconSize + 10),
    };

    public DisplayRules(IReadOnlyList<DisplayRule> rules, RowSpacing spacing = RowSpacing.Standard)
    {
        if (!Enum.IsDefined(spacing)) throw new InvalidDataException("Select a row spacing.");
        Spacing = spacing;
        var ids = new HashSet<Guid>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkedRules = new List<DisplayRule>();
        foreach (var item in rules)
        {
            if (checkedRules.Count == Maximum) throw new InvalidDataException($"Keep up to {Maximum} display rules.");
            if (item == null || item.Id == Guid.Empty || !ids.Add(item.Id) || !Enum.IsDefined(item.Effect))
                throw new InvalidDataException("Choose a valid, distinct display rule.");
            if (string.IsNullOrWhiteSpace(item.Name) || item.Name.Length > 48 || item.Name.Any(char.IsControl))
                throw new InvalidDataException("Give each rule a name of up to 48 characters.");
            if (!names.Add(item.Name.Trim())) throw new InvalidDataException($"Two rules are called {item.Name.Trim()}.");
            if (string.IsNullOrWhiteSpace(item.Formula) || item.Formula.Length > 512)
                throw new InvalidDataException($"Enter a formula of up to 512 characters for {item.Name}.");
            var rule = item with { Name = item.Name.Trim(), Formula = item.Formula.Trim() };
            var expression = FileExpression.Parse(rule.Formula, requirePredicate: rule.Effect != DisplayEffect.Column, allowIndex: false);
            checkedRules.Add(rule);
            if (rule.Effect == DisplayEffect.Column) _columns.Add(rule.ColumnId, expression);
            else _marks.Add((rule, expression));
        }
        Rules = checkedRules.AsReadOnly();
    }

    public string ToJson() => JsonSerializer.Serialize(new Document([.. Rules], Spacing));

    public static DisplayRules FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 120_000) return Empty;
        try
        {
            return JsonSerializer.Deserialize<Document>(json) is { Rules: { } rules } doc
                ? new DisplayRules(rules, doc.Spacing) : Empty;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { return Empty; }
    }

    public DisplayRule? Highlight(FileVariables file)
    {
        foreach (var (rule, test) in _marks)
        {
            try { if (test.Matches(file)) return rule; }
            catch (InvalidDataException) { } // One missing date must not suppress the next rule.
        }
        return null;
    }

    public bool HasColumn(string id) => _columns.ContainsKey(id);

    public string Cell(string id, FileVariables file)
    {
        if (!_columns.TryGetValue(id, out var expression)) return "";
        try { return expression.Format(file); }
        catch (InvalidDataException) { return "—"; }
    }

    /// <summary>Evaluate once per entry. Numeric results sort as numbers, missing results always go last.</summary>
    internal IReadOnlyList<FileEntry> Sort(string column, IReadOnlyList<FileEntry> entries,
        bool ascending, bool foldersFirst, bool naturalSort)
    {
        var expression = _columns[column];
        var rows = new (FileEntry Entry, object? Value)[entries.Count];
        var now = DateTimeOffset.Now;
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            object? value;
            try { value = expression.Evaluate(FileVariables.From(entry, now)); }
            catch (InvalidDataException) { value = null; }
            rows[i] = (entry, value);
        }
        var compare = EntryPresentation.TextOrder(naturalSort);
        Array.Sort(rows, (a, b) =>
        {
            if (foldersFirst && a.Entry.IsDir != b.Entry.IsDir) return a.Entry.IsDir ? -1 : 1;
            if ((a.Value is null) != (b.Value is null)) return a.Value is null ? 1 : -1;
            var order = (a.Value, b.Value) switch
            {
                (decimal n, decimal m) => n.CompareTo(m),
                (bool x, bool y) => x.CompareTo(y),
                (string s, string t) => compare(s, t),
                _ => 0,
            };
            if (order != 0) return ascending ? order : -order;
            var name = compare(a.Entry.Name, b.Entry.Name);
            return name != 0 ? name : StringComparer.Ordinal.Compare(a.Entry.Path, b.Entry.Path);
        });
        return Array.ConvertAll(rows, row => row.Entry);
    }
}
