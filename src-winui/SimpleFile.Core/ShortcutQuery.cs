namespace SimpleFile.Core;

/// <summary>Use the same search in the F1 list and the editable Settings list.</summary>
internal sealed class ShortcutQuery
{
    private readonly string[] _words;
    private readonly KeyboardShortcutGesture? _gesture;
    private const StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;

    internal ShortcutQuery(string query)
    {
        _words = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var chord = string.Concat(_words);
        if (chord.Contains('+') && KeyboardShortcutMap.TryParseShortcut(chord, out var gesture, out _))
            _gesture = gesture;
    }

    internal bool Matches(KeyboardShortcut definition, IEnumerable<string> shortcuts)
    {
        if (_gesture != null)
            return definition == KeyboardShortcutMap.FixedBinding(_gesture)
                || shortcuts.Any(key => KeyboardShortcutMap.Overlaps(_gesture, key));

        if (_words.Length == 0) return true;
        var text = KeyboardShortcutMap.FormatShortcuts(shortcuts);
        return _words.All(word => definition.Label.Contains(word, IgnoreCase)
            || definition.Id.Contains(word, IgnoreCase) || text.Contains(word, IgnoreCase)
            || definition.Group.Contains(word, IgnoreCase));
    }
}
