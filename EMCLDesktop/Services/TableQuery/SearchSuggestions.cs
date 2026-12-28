namespace EMCLDesktop.Services.TableQuery;

public static class SearchSuggestions
{
    private static readonly string[] Operators = [">", "<", "=", "!=", "contains"];

    public static IReadOnlyList<SearchSuggestion> Get(string text, int caret,
        IReadOnlyList<QueryColumn> columns)
    {
        if (caret < 0 || caret > text.Length) return [];
        int start = TermStart(text, caret);
        if (start < 0) return [];

        while (start < caret && char.IsWhiteSpace(text[start])) start++;
        if (start < caret && text[start] == '[')
        {
            int closing = text.IndexOf(']', start, caret - start);
            if (closing >= 0)
                return SuggestOperators(text, closing + 1, caret);
        }

        int end = start;
        while (end < text.Length && text[end] is not ('&' or '|' or '(' or ')' or '<' or '>' or '=' or '!' or '"'))
        {
            if (end >= caret && char.IsWhiteSpace(text[end])) break;
            if (text[end++] == ']') break;
        }
        if (end < caret) return [];
        string prefix = text[start..caret].Trim().TrimStart('[');
        if (prefix.Contains(']')) return [];

        var matches = new List<SearchSuggestion>();
        foreach (var column in columns)
        {
            string number = column.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!number.StartsWith(prefix, StringComparison.Ordinal) &&
                !column.Name.Contains(prefix, StringComparison.OrdinalIgnoreCase) &&
                column.Obis?.Contains(prefix, StringComparison.OrdinalIgnoreCase) != true)
                continue;

            string insertion = $"[{number}]";
            string label = string.IsNullOrWhiteSpace(column.Obis) || column.Obis == "—"
                ? $"{insertion} {column.Name}"
                : $"{insertion} {column.Obis} · {column.Name}";
            matches.Add(new(label, insertion, start, end - start));
        }
        return matches;
    }

    private static int TermStart(string text, int caret)
    {
        bool quoted = false;
        bool inContains = false;
        int start = 0;
        for (int i = 0; i < caret; i++)
        {
            char ch = text[i];
            if (quoted && ch == '\\')
            {
                i++;
                continue;
            }
            if (ch == '"') quoted = !quoted;
            if (quoted) continue;
            if (ch == ')') inContains = false;
            if (ch is '&' or '|')
            {
                start = i + 1;
                inContains = false;
            }
            else if (ch == '(')
            {
                // Parentheses after contains enclose a literal, not a group.
                inContains = text.AsSpan(start, i - start).TrimEnd()
                    .EndsWith("contains", StringComparison.OrdinalIgnoreCase);
                if (!inContains) start = i + 1;
            }
        }
        return quoted || inContains ? -1 : start;
    }

    private static IReadOnlyList<SearchSuggestion> SuggestOperators(string text, int start, int caret)
    {
        while (start < caret && char.IsWhiteSpace(text[start])) start++;
        int end = start;
        while (end < text.Length && (char.IsAsciiLetter(text[end]) || text[end] is '<' or '>' or '=' or '!'))
            end++;
        if (end < caret) return [];

        string prefix = text[start..caret];
        var matches = new List<SearchSuggestion>();
        foreach (string op in Operators)
        {
            if (!op.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (op == "contains" && !text.AsSpan(end).TrimStart().StartsWith("(", StringComparison.Ordinal))
                matches.Add(new(op, "contains(\"\")", start, end - start, "contains(\"".Length));
            else
                matches.Add(new(op, op, start, end - start));
        }
        return matches;
    }
}
