using System.Globalization;
using System.Text;
using SimpleFile.Ipc;

namespace SimpleFile.Core;

/// <summary>One compiled filter for the visible entries, progressive preview and selection check.
/// Keep in sync with listing_filter.rs using ipc/fixtures/folder-filters.json.</summary>
internal sealed class FolderFilter
{
    private readonly List<Pattern> _include = [];
    private readonly List<Pattern> _exclude = [];
    private bool? _folder;
    private ulong _minimum;
    private ulong _maximum = ulong.MaxValue;
    public string? Error { get; }

    public FolderFilter(string query)
    {
        Error = Parse(query.Trim());
    }

    private string? Parse(string text)
    {
        if (text.Length == 0) return null;
        if (text.Length > 2048) return "Use up to 2,048 characters.";
        if (text.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
        {
            _include.Add(new(text[5..].Trim(), false));
            return null;
        }
        // Preserve literal semicolons and exclamation marks in ordinary Windows filenames.
        if (text.AsSpan().IndexOfAny('*', '?', ':') < 0)
        {
            _include.Add(new(text, false));
            return null;
        }
        var parts = text.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 32) return "Use up to 32 filter terms.";
        foreach (var part in parts)
        {
            var colon = part.IndexOf(':');
            if (colon >= 0)
            {
                var arg = part[(colon + 1)..].Trim().ToLowerInvariant();
                switch (part[..colon].Trim().ToLowerInvariant())
                {
                    case "kind":
                        if (arg is not ("file" or "files" or "folder" or "folders"))
                            return "Choose kind:file or kind:folder.";
                        if (!SetKind(arg is "folder" or "folders")) return "Choose files or folders. Size applies only to files.";
                        break;
                    case "size":
                        if (!SetKind(false)) return "Size applies only to files.";
                        if (!Limit(arg)) return "Check the size range. Try size:>=2MiB.";
                        break;
                    default:
                        return "Use kind: or size: for a condition, or name: for literal text.";
                }
                continue;
            }
            var exclude = part[0] == '!';
            var value = exclude ? part[1..].Trim() : part;
            if (value.Length == 0) return "Enter a name or mask after !.";
            (exclude ? _exclude : _include).Add(new(value, value.AsSpan().IndexOfAny('*', '?') >= 0));
        }
        return null;
    }

    private bool SetKind(bool folder)
    {
        _folder ??= folder;
        return _folder == folder;
    }

    private bool Limit(string arg)
    {
        var count = arg.StartsWith("<=", StringComparison.Ordinal) || arg.StartsWith(">=", StringComparison.Ordinal)
            ? 2 : arg.Length > 0 && arg[0] is '<' or '>' or '=' ? 1 : 0;
        var op = arg[..count];
        var size = arg.AsSpan(count).Trim();
        var digits = 0;
        while (digits < size.Length && char.IsAsciiDigit(size[digits])) digits++;
        if (!ulong.TryParse(size[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out var amount)) return false;
        ulong factor = size[digits..].Trim() switch
        {
            "" or "b" => 1,
            "kb" => 1_000, "mb" => 1_000_000, "gb" => 1_000_000_000, "tb" => 1_000_000_000_000,
            "kib" => 1UL << 10, "mib" => 1UL << 20, "gib" => 1UL << 30, "tib" => 1UL << 40,
            _ => 0,
        };
        if (factor == 0 || amount > ulong.MaxValue / factor) return false;
        var value = amount * factor;
        if ((op == "<" && value == 0) || (op == ">" && value == ulong.MaxValue)) return false;
        if (!op.StartsWith('<')) _minimum = Math.Max(_minimum, op == ">" ? value + 1 : value);
        if (!op.StartsWith('>')) _maximum = Math.Min(_maximum, op == "<" ? value - 1 : value);
        return _minimum <= _maximum;
    }

    public bool Matches(FileEntry entry, bool showHidden) =>
        (showHidden || !EntryPresentation.IsHiddenFromUser(entry)) && Matches(entry.Name, entry.IsDir, entry.Size);

    public bool Matches(string name, bool isFolder, ulong size)
    {
        if (Error != null || _folder.HasValue && isFolder != _folder.Value || size < _minimum || size > _maximum) return false;
        foreach (var pattern in _exclude) if (pattern.Matches(name)) return false;
        foreach (var pattern in _include) if (pattern.Matches(name)) return true;
        return _include.Count == 0;
    }

    private readonly struct Pattern
    {
        private readonly string _value;
        private readonly bool _mask;
        private readonly string? _literal;

        internal Pattern(string value, bool mask)
        {
            _value = value;
            _mask = mask;
            // Resolve common extension, prefix and substring masks once per edit.
            if (!mask || !Ascii.IsValid(value)) return;
            var literal = value.Trim('*');
            if (literal.AsSpan().IndexOfAny('*', '?') < 0) _literal = literal;
        }

        internal bool Matches(string name)
        {
            if (!_mask) return name.Contains(_value, StringComparison.OrdinalIgnoreCase);
            // Rune casing and OrdinalIgnoreCase differ for some Unicode letters
            // (for example long s). Keep the original mask for those names.
            if (_literal is not null && Ascii.IsValid(name))
            {
                if (!_value.StartsWith('*')) return name.StartsWith(_literal, StringComparison.OrdinalIgnoreCase);
                if (!_value.EndsWith('*')) return name.EndsWith(_literal, StringComparison.OrdinalIgnoreCase);
                return name.Contains(_literal, StringComparison.OrdinalIgnoreCase);
            }
            // Advance by Unicode scalar so ? matches one supplementary character.
            var pattern = 0;
            var at = 0;
            var resume = -1;
            var retry = 0;
            while (at < name.Length)
            {
                if (pattern < _value.Length && _value[pattern] == '*')
                {
                    if (++pattern == _value.Length) return true;
                    resume = pattern;
                    retry = at;
                    continue;
                }
                if (Rune.TryGetRuneAt(name, at, out var actual) && pattern < _value.Length
                    && Rune.TryGetRuneAt(_value, pattern, out var token)
                    && (token.Value == '?' || token == actual || Rune.ToUpperInvariant(token) == Rune.ToUpperInvariant(actual)))
                {
                    pattern += token.Utf16SequenceLength;
                    at += actual.Utf16SequenceLength;
                    continue;
                }
                if (resume < 0 || !Rune.TryGetRuneAt(name, retry, out var previous)) return false;
                retry += previous.Utf16SequenceLength;
                at = retry;
                pattern = resume;
            }
            while (pattern < _value.Length && _value[pattern] == '*') pattern++;
            return pattern == _value.Length;
        }
    }
}
