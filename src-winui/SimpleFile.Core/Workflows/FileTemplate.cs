using System.Text;

namespace SimpleFile.Core;

/// <summary>One-pass template parser. Only authored expressions are compiled.
/// A brace in a supplied filename is always data, even next to a token.</summary>
internal static class FileTemplate
{
    internal sealed record Part(string Text, bool Literal = false, FileExpression? Formula = null);

    internal static IReadOnlyList<Part> Parse(string template, Action<string> validateToken)
    {
        var parts = new List<Part>();
        var literal = new StringBuilder();
        void Flush()
        {
            if (literal.Length == 0) return;
            parts.Add(new(literal.ToString(), Literal: true));
            literal.Clear();
        }
        for (var i = 0; i < template.Length; i++)
        {
            var ch = template[i];
            if (ch is not ('{' or '}')) { literal.Append(ch); continue; }
            if (i + 1 < template.Length && template[i + 1] == ch) { literal.Append(ch); i++; continue; }
            Flush();
            var expression = i + 1 < template.Length && template[i + 1] == '=';
            var end = expression ? ExpressionEnd(template, i + 2) : template.IndexOf('}', i + 1);
            if (ch == '}' || end < 0) throw new InvalidDataException("Double a literal brace, for example {{name}}.");
            var token = template[(i + 1)..end];
            if (expression)
            {
                parts.Add(new(token, Formula: FileExpression.Parse(token[1..])));
            }
            else
            {
                validateToken(token);
                parts.Add(new(token));
            }
            if (parts.Count > 256) throw new InvalidDataException("Use a shorter template.");
            i = end;
        }
        Flush();
        return parts;
    }

    private static int ExpressionEnd(string template, int start)
    {
        char quote = '\0';
        for (var i = start; i < template.Length; i++)
        {
            var c = template[i];
            if (quote != '\0')
            {
                if (c != quote) continue;
                if (i + 1 < template.Length && template[i + 1] == quote) i++;
                else quote = '\0';
            }
            else if (c is '"' or '\'') quote = c;
            else if (c == '}') return i;
        }
        return -1;
    }
}
