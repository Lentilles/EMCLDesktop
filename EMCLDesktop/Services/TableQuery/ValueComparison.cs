using System.Globalization;

namespace EMCLDesktop.Services.TableQuery;

public static class ValueComparison
{
    private static readonly string[] DateTimeFormats =
    [
        "yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss.FFFFFFF",
        "yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", "yyyy-MM-dd'T'HH:mm",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mmK"
    ];

    public static QueryResult Prepare(QueryResult parsed, IReadOnlyList<QueryColumn> columns)
    {
        if (parsed.Error != null || parsed.Root == null) return parsed;
        return PrepareNode(parsed.Root, columns);
    }

    private static QueryResult PrepareNode(QueryNode node, IReadOnlyList<QueryColumn> columns)
    {
        if (node is QueryGroup group)
        {
            var children = new QueryNode[group.Children.Count];
            for (int i = 0; i < children.Length; i++)
            {
                var result = PrepareNode(group.Children[i], columns);
                if (result.Error != null) return result;
                children[i] = result.Root!;
            }
            return new(group with { Children = children }, null);
        }

        var condition = (QueryCondition)node;
        var type = columns.First(column => column.Number == condition.Column).Type;
        if (condition.Operator == ComparisonOperator.Contains) return new(condition, null);
        var literal = ConvertLiteral(condition.Literal, type);
        if (literal == null)
        {
            var expected = type switch
            {
                ColumnType.Number => "число",
                ColumnType.DateTime => "дату и время в кавычках, например \"2026-01-31 10:30:00\"",
                ColumnType.Date => "дату в кавычках, например \"2026-01-31\"",
                ColumnType.Time => "время в кавычках, например \"10:30:00\"",
                ColumnType.Boolean => "true или false",
                _ => "текст в кавычках"
            };
            return new(null, new($"Для колонки [{condition.Column}] укажите {expected}.",
                condition.Start, condition.Length));
        }
        return new(condition with { Literal = literal }, null);
    }

    private static object? ConvertLiteral(object value, ColumnType type)
    {
        var culture = CultureInfo.InvariantCulture;
        if (type is ColumnType.Unknown or ColumnType.Mixed) return value;
        if (type == ColumnType.Number && value is decimal or double) return value;
        if (type == ColumnType.Boolean && value is bool) return value;
        if (value is not string text) return null;
        if (type == ColumnType.Text) return text;
        if (type == ColumnType.DateTime && DateTimeOffset.TryParseExact(text, DateTimeFormats, culture,
                DateTimeStyles.AssumeUniversal, out var dateTime)) return dateTime;
        if (type == ColumnType.Date && DateOnly.TryParseExact(text, "yyyy-MM-dd", culture,
                DateTimeStyles.None, out var date)) return date;
        if (type == ColumnType.Time && TimeOnly.TryParseExact(text, ["HH:mm", "HH:mm:ss.FFFFFFF"], culture,
                DateTimeStyles.None, out var time)) return time;
        return null;
    }

    public static bool Matches(IQueryCell cell, QueryCondition condition)
    {
        if (condition.Operator == ComparisonOperator.Contains)
            return cell.DisplayText.Contains((string)condition.Literal, StringComparison.OrdinalIgnoreCase);

        var value = cell.QueryValue;
        if (value == null || !Compatible(value, condition.Literal)) return false;
        int comparison = Compare(value, condition.Literal, false);
        return condition.Operator switch
        {
            ComparisonOperator.Greater => comparison > 0,
            ComparisonOperator.Less => comparison < 0,
            ComparisonOperator.Equal => comparison == 0,
            ComparisonOperator.NotEqual => comparison != 0,
            _ => false
        };
    }

    private static bool Compatible(object a, object b) =>
        a.GetType() == b.GetType() || a is decimal or double && b is decimal or double;

    public static int Compare(object? a, object? b, bool descending)
    {
        if (a == null) return b == null ? 0 : 1;
        if (b == null) return -1;
        if (descending) (a, b) = (b, a);
        if (!Compatible(a, b)) return string.CompareOrdinal(a.GetType().Name, b.GetType().Name);
        if (a is string text) return StringComparer.OrdinalIgnoreCase.Compare(text, (string)b);
        if (a is decimal number && b is double floating) return CompareNumber(number, floating);
        if (a is double other && b is decimal exact) return -CompareNumber(exact, other);
        return ((IComparable)a).CompareTo(b);
    }

    private static int CompareNumber(decimal number, double floating)
    {
        // Keep integer precision even when a column mixes UInt64 and floating point values.
        if (floating >= (double)decimal.MaxValue) return -1;
        if (floating <= (double)decimal.MinValue || double.IsNaN(floating)) return 1;
        if (Math.Truncate(floating) == floating) return number.CompareTo((decimal)(Int128)floating);
        return ((double)number).CompareTo(floating);
    }
}
