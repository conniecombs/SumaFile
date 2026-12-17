using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>All inputs to a formula are supplied by its caller. No I/O on the UI thread.</summary>
public readonly record struct FileVariables(string Path, string Name, decimal Bytes, bool IsFolder, bool IsHidden, bool IsLink,
    string Modified, string Created, DateTimeOffset Now, int Index = 1, FileAnnotation? Annotation = null, Tag[]? Labels = null)
{
    public static FileVariables From(FileEntry entry, DateTimeOffset now, int index = 1) =>
        new(entry.Path, entry.Name, entry.Size, entry.IsDir, entry.IsHidden, entry.IsSymlink, entry.Modified, entry.Created, now, index, entry.Annotation, entry.Labels);

    internal DateTimeOffset? Date(string source)
    {
        if (source == "today") return Now;
        var raw = source == "modified" ? Modified : Created;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed)
            ? parsed.ToLocalTime() : null;
    }
}

/// <summary>
/// A bounded, side-effect free expression shared by workflow filters, computed
/// columns and file styling. Parsing and type checks happen before evaluating any row.
/// </summary>
public sealed partial class FileExpression
{
    private enum Kind { Text, Number, Boolean }
    private sealed record Node(Kind Type, Func<FileVariables, object> Value);
    private readonly Node _root;

    public bool IsPredicate => _root.Type == Kind.Boolean;
    public bool IsNumber => _root.Type == Kind.Number;
    public string Source { get; }

    private FileExpression(string source, Node root) => (Source, _root) = (source, root);

    public static FileExpression Parse(string source, bool requirePredicate = false, bool allowIndex = true)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 2048)
            throw new InvalidDataException("Enter a formula of up to 2,048 characters.");
        var result = new FileExpression(source, new Parser(source, allowIndex).Parse());
        if (requirePredicate && !result.IsPredicate)
            throw new InvalidDataException("A condition must return true or false. Try size > 0.");
        return result;
    }

    public bool Matches(FileVariables file) => IsPredicate ? (bool)Evaluate(file)
        : throw new InvalidDataException("A condition must return true or false.");

    public string Format(FileVariables file) => Text(Evaluate(file));

    internal object Evaluate(FileVariables file)
    {
        try { return _root.Value(file); }
        catch (Exception ex) when (ex is ArithmeticException or ArgumentException or FormatException)
        {
            throw new InvalidDataException($"Cannot evaluate the formula for {file.Name}. {ex.Message}", ex);
        }
    }

    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    private const int MaxText = 32767;
    private static string Text(object value) => value switch
    {
        string text => text,
        decimal number => number.ToString("0.############################", Invariant),
        bool flag => flag ? "true" : "false",
        _ => throw new InvalidDataException("Unknown formula result."),
    };
    private static string Bounded(string text) => text.Length <= MaxText ? text : throw new InvalidDataException("Formula output is too long.");

    private sealed class Parser(string source, bool allowIndex)
    {
        private int _at, _nodes;
        private InvalidDataException Error(string message) => new($"{message} (character {_at + 1}).");
        private void Skip() { while (_at < source.Length && char.IsWhiteSpace(source[_at])) _at++; }
        private bool Eat(string op)
        {
            Skip();
            if (!source.AsSpan(_at).StartsWith(op, StringComparison.Ordinal)) return false;
            _at += op.Length;
            return true;
        }

        public Node Parse()
        {
            var node = Expression(0, 0);
            Skip();
            if (_at != source.Length) throw Error("Unexpected text");
            return node;
        }

        private static readonly (string Op, int Rank)[] Operators =
        [
            ("||", 1), ("&&", 2), ("==", 3), ("!=", 3), ("<=", 3), (">=", 3),
            ("<", 3), (">", 3), ("+", 4), ("-", 4), ("*", 5), ("/", 5), ("%", 5),
        ];

        private Node Expression(int minimum, int depth)
        {
            if (depth > 24 || ++_nodes > 160) throw Error("The formula is too complex");
            Skip();
            var left = Primary(depth + 1);
            while (true)
            {
                Skip();
                var found = false;
                foreach (var (op, rank) in Operators)
                {
                    if (rank < minimum || !Eat(op)) continue;
                    left = Combine(op, left, Expression(rank + 1, depth + 1));
                    found = true;
                    break;
                }
                if (!found) return left;
            }
        }

        private Node Primary(int depth)
        {
            if (_at >= source.Length) throw Error("Expected a value");
            if (Eat("("))
            {
                var value = Expression(0, depth);
                if (!Eat(")")) throw Error("Expected a closing parenthesis");
                return value;
            }
            if (Eat("!"))
            {
                var value = Expression(6, depth);
                Require(value, Kind.Boolean);
                return new(Kind.Boolean, f => !(bool)value.Value(f));
            }
            if (Eat("-"))
            {
                var value = Expression(6, depth);
                Require(value, Kind.Number);
                return new(Kind.Number, f => -(decimal)value.Value(f));
            }
            var start = _at;
            var ch = source[start];
            if (ch is '"' or '\'')
            {
                _at++;
                var literal = new StringBuilder();
                while (_at < source.Length)
                {
                    var c = source[_at++];
                    if (c != ch) { literal.Append(c); continue; }
                    if (_at < source.Length && source[_at] == ch) { literal.Append(ch); _at++; continue; }
                    var result = literal.ToString();
                    return new(Kind.Text, _ => result);
                }
                throw Error("Close the quoted text");
            }
            if (char.IsAsciiDigit(ch))
            {
                while (_at < source.Length && (char.IsAsciiDigit(source[_at]) || source[_at] == '.')) _at++;
                if (!decimal.TryParse(source.AsSpan(start, _at - start), NumberStyles.AllowDecimalPoint, Invariant, out var n))
                    throw Error("Invalid number");
                var unit = _at;
                while (_at < source.Length && char.IsAsciiLetter(source[_at])) _at++;
                var factor = source[unit.._at].ToLowerInvariant() switch
                {
                    "" or "b" => 1m, "kib" => 1024m, "mib" => 1048576m, "gib" => 1073741824m, "tib" => 1099511627776m,
                    "kb" => 1000m, "mb" => 1000000m, "gb" => 1000000000m, "tb" => 1000000000000m,
                    _ => throw Error("Unknown size unit"),
                };
                if (n > decimal.MaxValue / factor) throw Error("Number is too large");
                var value = n * factor;
                return new(Kind.Number, _ => value);
            }
            if (!char.IsAsciiLetter(ch)) throw Error("Expected a field, number or quoted text");
            while (_at < source.Length && (char.IsAsciiLetterOrDigit(source[_at]) || source[_at] == '_')) _at++;
            var name = source[start.._at].ToLowerInvariant();
            if (!Eat("(")) return Field(name);
            var args = new List<Node>();
            if (!Eat(")"))
            {
                do { args.Add(Expression(0, depth)); } while (Eat(","));
                if (!Eat(")")) throw Error("Expected a comma or closing parenthesis");
            }
            return Call(name, args.ToArray());
        }

        private void Require(Node node, Kind type)
        {
            if (node.Type != type) throw Error($"Expected {type.ToString().ToLowerInvariant()}");
        }

        private Node Combine(string op, Node a, Node b)
        {
            if (op is "&&" or "||")
            {
                Require(a, Kind.Boolean);
                Require(b, Kind.Boolean);
                return new(Kind.Boolean, f => op == "&&" ? (bool)a.Value(f) && (bool)b.Value(f)
                    : (bool)a.Value(f) || (bool)b.Value(f));
            }
            if (op == "+" && (a.Type == Kind.Text || b.Type == Kind.Text))
                return new(Kind.Text, f => Bounded(Text(a.Value(f)) + Text(b.Value(f))));
            if (op is "+" or "-" or "*" or "/" or "%")
            {
                Require(a, Kind.Number);
                Require(b, Kind.Number);
                return new(Kind.Number, f =>
                {
                    var x = (decimal)a.Value(f);
                    var y = (decimal)b.Value(f);
                    return op switch { "+" => x + y, "-" => x - y, "*" => x * y, "/" => x / y, _ => x % y };
                });
            }
            Require(b, a.Type);
            return new(Kind.Boolean, f =>
            {
                var left = a.Value(f);
                var right = b.Value(f);
                var sign = a.Type switch
                {
                    Kind.Number => ((decimal)left).CompareTo((decimal)right),
                    Kind.Boolean => ((bool)left).CompareTo((bool)right),
                    _ => string.Compare((string)left, (string)right, IgnoreCase),
                };
                return op switch { "==" => sign == 0, "!=" => sign != 0, "<" => sign < 0, ">" => sign > 0, "<=" => sign <= 0, _ => sign >= 0 };
            });
        }

        private Node Field(string name) => name switch
        {
            "true" or "false" => new(Kind.Boolean, _ => name == "true"),
            "isfolder" => new(Kind.Boolean, f => f.IsFolder),
            "ishidden" => new(Kind.Boolean, f => f.IsHidden),
            "islink" => new(Kind.Boolean, f => f.IsLink),
            "path" => new(Kind.Text, f => f.Path),
            "name" => new(Kind.Text, f => f.Name),
            "parent" => new(Kind.Text, f => Path.GetDirectoryName(f.Path) ?? ""),
            "folder" => new(Kind.Text, f => Path.GetFileName(Path.GetDirectoryName(f.Path)) ?? ""),
            "stem" => new(Kind.Text, f => f.IsFolder ? f.Name : Path.GetFileNameWithoutExtension(f.Name)),
            "ext" => new(Kind.Text, f => f.IsFolder ? "" : Path.GetExtension(f.Name).TrimStart('.').ToLowerInvariant()),
            "suffix" => new(Kind.Text, f => f.IsFolder ? "" : Path.GetExtension(f.Name)),
            "rating" => new(Kind.Number, f => (decimal)(f.Annotation?.Rating ?? 0)),
            "labels" => new(Kind.Text, f => EntryPresentation.LabelsText(f.Labels)),
            "note" => new(Kind.Text, f => f.Annotation?.Note ?? ""),
            "size" or "bytes" => new(Kind.Number, f => f.Bytes),
            "index" when !allowIndex => throw Error("Row numbers change with sorting. Choose a file field instead"),
            "index" => new(Kind.Number, f => (decimal)f.Index),
            "age" => new(Kind.Number, f => f.Date("modified") is { } date
                ? (decimal)(f.Now.Date - date.Date).Days : throw new InvalidDataException("Modified date unavailable.")),
            "modified" or "created" or "today" => new(Kind.Text, f => f.Date(name)?.ToString("yyyy-MM-dd", Invariant) ?? ""),
            _ => throw Error($"Unknown field '{name}'"),
        };

        private Node Call(string name, Node[] args)
        {
            void Signature(params Kind[] types)
            {
                if (args.Length != types.Length) throw Error($"{name} takes {types.Length} arguments");
                for (var n = 0; n < types.Length; n++) Require(args[n], types[n]);
            }
            string Str(FileVariables f, int i = 0) => Text(args[i].Value(f));
            decimal Num(FileVariables f, int i = 0) => (decimal)args[i].Value(f);
            int Whole(FileVariables f, int i, int limit)
            {
                var n = Num(f, i);
                if (n < 0 || n > limit || decimal.Truncate(n) != n)
                    throw new InvalidDataException($"{name} expects a whole number from 0 to {limit}.");
                return (int)n;
            }

            const Kind text = Kind.Text, num = Kind.Number;
            switch (name)
            {
                case "haslabel":
                    Signature(text);
                    return new(Kind.Boolean, f =>
                    {
                        var label = Str(f);
                        return f.Labels?.Any(item => item.Name.Equals(label, IgnoreCase)) == true;
                    });
                case "if":
                    if (args.Length != 3) throw Error("if takes a condition and two results");
                    Require(args[0], Kind.Boolean);
                    Require(args[2], args[1].Type);
                    return new(args[1].Type, f => ((bool)args[0].Value(f) ? args[1] : args[2]).Value(f));
                case "upper": case "lower": case "trim": case "title": case "length":
                    Signature(text);
                    return new(name == "length" ? num : text, f =>
                    {
                        var s = Str(f);
                        return name switch
                        {
                            "upper" => s.ToUpperInvariant(), "lower" => s.ToLowerInvariant(), "trim" => s.Trim(),
                            "title" => Invariant.TextInfo.ToTitleCase(s.ToLowerInvariant()),
                            _ => (decimal)new StringInfo(s).LengthInTextElements,
                        };
                    });
                case "contains": case "starts": case "ends": case "glob":
                    Signature(text, text);
                    return new(Kind.Boolean, f =>
                    {
                        var s = Str(f);
                        var pattern = Str(f, 1);
                        return name switch
                        {
                            "contains" => s.Contains(pattern, IgnoreCase),
                            "starts" => s.StartsWith(pattern, IgnoreCase),
                            "ends" => s.EndsWith(pattern, IgnoreCase),
                            _ => pattern.Length <= 512 ? FileSystemName.MatchesSimpleExpression(pattern, s, true)
                                : throw new InvalidDataException("Use a pattern of up to 512 characters."),
                        };
                    });
                case "replace":
                    Signature(text, text, text);
                    return new(text, f =>
                    {
                        var input = Str(f);
                        var old = Str(f, 1);
                        var replacement = Str(f, 2);
                        if (old.Length == 0) throw new InvalidDataException("Enter the text to replace.");
                        if (replacement.Length > old.Length)
                        {
                            var size = input.Length;
                            for (var n = input.IndexOf(old, StringComparison.Ordinal); n >= 0;
                                n = input.IndexOf(old, n + old.Length, StringComparison.Ordinal))
                            {
                                size += replacement.Length - old.Length;
                                if (size > MaxText) throw new InvalidDataException("Replacement text is too long.");
                            }
                        }
                        return input.Replace(old, replacement, StringComparison.Ordinal);
                    });
                case "slice":
                    Signature(text, num, num);
                    return new(text, f =>
                    {
                        var input = new StringInfo(Str(f));
                        var start = Whole(f, 1, MaxText);
                        var length = Whole(f, 2, MaxText);
                        return start >= input.LengthInTextElements ? ""
                            : input.SubstringByTextElements(start, Math.Min(input.LengthInTextElements - start, length));
                    });
                case "pad":
                    Signature(num, num);
                    return new(text, f => Text(Num(f)).PadLeft(Whole(f, 1, 32), '0'));
                case "round":
                    Signature(num, num);
                    return new(num, f => Math.Round(Num(f), Whole(f, 1, 12), MidpointRounding.AwayFromZero));
                case "human":
                    Signature(num);
                    return new(text, f => EntryPresentation.FormatFileSize((ulong)Num(f)));
                case "date":
                    Signature(text, text);
                    return new(text, f =>
                    {
                        var input = Str(f);
                        var format = Str(f, 1);
                        if (format.Length is < 1 or > 48) throw new InvalidDataException("Use a date format of up to 48 characters.");
                        return input.Length == 0 ? "" : DateOnly.ParseExact(input, "yyyy-MM-dd", Invariant).ToString(format, Invariant);
                    });
                default: throw Error($"Unknown function '{name}'");
            }
        }
    }
}
