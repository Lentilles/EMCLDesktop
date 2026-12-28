using System.Globalization;
using System.Text;

namespace EMCLDesktop.Services.TableQuery;

public static class ExpressionParser
{
    public static QueryResult Parse(string text, IReadOnlyList<QueryColumn> columns)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(null, null);

        try
        {
            return new(new Reader(text, columns).Read(), null);
        }
        catch (ParseFailure failure)
        {
            return new(null, failure.Error);
        }
    }

    private sealed class ParseFailure(QueryError error) : Exception
    {
        public QueryError Error { get; } = error;
    }

    private sealed class Reader(string text, IReadOnlyList<QueryColumn> columns)
    {
        private const int MaxDepth = 64;
        private int position;

        public QueryNode Read()
        {
            var root = ReadOr(0);
            SkipWhitespace();
            if (position != text.Length) throw Error("Ожидался оператор & или |.");
            return root;
        }

        private QueryNode ReadOr(int depth)
        {
            var first = ReadAnd(depth);
            if (!Take("|")) return first;

            var children = new List<QueryNode> { first };
            do children.Add(ReadAnd(depth)); while (Take("|"));
            return new QueryGroup(false, children);
        }

        private QueryNode ReadAnd(int depth)
        {
            var first = ReadTerm(depth);
            if (!Take("&")) return first;

            var children = new List<QueryNode> { first };
            do children.Add(ReadTerm(depth)); while (Take("&"));
            return new QueryGroup(true, children);
        }

        private QueryNode ReadTerm(int depth)
        {
            SkipWhitespace();
            int start = position;
            if (Take("("))
            {
                if (depth >= MaxDepth) throw Error("Слишком много вложенных групп.", start);
                var group = ReadOr(depth + 1);
                if (!Take(")")) throw Error("Ожидалась закрывающая скобка ).");
                return group;
            }

            int column = ReadColumn();
            var op = ReadOperator();
            object literal;
            if (op == ComparisonOperator.Contains)
            {
                if (!Take("(")) throw Error("После contains ожидалась скобка (.");
                literal = ReadString();
                if (!Take(")")) throw Error("Ожидалась закрывающая скобка ).");
            }
            else
            {
                literal = ReadLiteral();
            }
            return new QueryCondition(column, op, literal, start, position - start);
        }

        private int ReadColumn()
        {
            int start = position;
            if (!Take("[")) throw Error("Укажите номер колонки в квадратных скобках.");
            int numberStart = position;
            while (position < text.Length && char.IsAsciiDigit(text[position])) position++;
            if (!int.TryParse(text.AsSpan(numberStart, position - numberStart), NumberStyles.None,
                    CultureInfo.InvariantCulture, out int number) || number < 1)
                throw Error("Ожидался номер колонки от 1.", numberStart);
            if (!Take("]")) throw Error("Ожидалась закрывающая скобка ].");
            if (!columns.Any(column => column.Number == number))
                throw Error($"Колонки [{number}] нет в таблице.", start);
            return number;
        }

        private ComparisonOperator ReadOperator()
        {
            if (Take(">")) return ComparisonOperator.Greater;
            if (Take("<")) return ComparisonOperator.Less;
            if (Take("=")) return ComparisonOperator.Equal;
            if (Take("!=")) return ComparisonOperator.NotEqual;
            if (Take("contains")) return ComparisonOperator.Contains;
            throw Error("Ожидался оператор >, <, =, != или contains.");
        }

        private object ReadLiteral()
        {
            SkipWhitespace();
            if (position < text.Length && text[position] == '"') return ReadString();

            int start = position;
            while (position < text.Length && !char.IsWhiteSpace(text[position]) &&
                   text[position] is not ('&' or '|' or ')'))
                position++;
            var token = text.AsSpan(start, position - start);
            if (bool.TryParse(token, out bool boolean)) return boolean;
            if (decimal.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number) &&
                number != 0)
                return number;
            if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double floating) &&
                double.IsFinite(floating))
            {
                if (floating == 0) return 0m;
                return floating;
            }
            throw Error("Ожидалось число, true, false или текст в двойных кавычках.", start);
        }

        private string ReadString()
        {
            if (!Take("\"")) throw Error("Ожидался текст в двойных кавычках.");
            int start = position - 1;
            var value = new StringBuilder();
            while (position < text.Length)
            {
                char ch = text[position++];
                if (ch == '"') return value.ToString();
                if (ch != '\\')
                {
                    value.Append(ch);
                    continue;
                }

                if (position == text.Length) throw Error("После \\ ожидался символ.", position - 1);
                value.Append(text[position++] switch
                {
                    '"' => '"',
                    '\\' => '\\',
                    'n' => '\n',
                    'r' => '\r',
                    't' => '\t',
                    _ => throw Error("Неизвестная последовательность после \\.", position - 2)
                });
            }
            throw Error("Ожидалась закрывающая кавычка.", start);
        }

        private bool Take(string token)
        {
            SkipWhitespace();
            if (!text.AsSpan(position).StartsWith(token, StringComparison.OrdinalIgnoreCase)) return false;
            position += token.Length;
            return true;
        }

        private void SkipWhitespace()
        {
            while (position < text.Length && char.IsWhiteSpace(text[position])) position++;
        }

        private ParseFailure Error(string message, int? start = null)
        {
            int offset = start ?? position;
            int length = Math.Max(position - offset, offset == text.Length ? 0 : 1);
            return new(new QueryError(message, offset, length));
        }
    }
}
