namespace EMCLDesktop.Services.TableQuery;

public enum ColumnType
{
    Unknown, Number, DateTime, Date, Time, Boolean, Text, Mixed
}

public sealed record QueryColumn(int Number, string Name, string? Obis, ColumnType Type);

// Values are decimal, double, DateTimeOffset, DateOnly, TimeOnly, bool, string or null.
// The display text is evaluated on demand because the user can change the encoding.
public interface IQueryCell
{
    object? QueryValue { get; }
    string DisplayText { get; }
}

public enum ComparisonOperator
{
    Greater, Less, Equal, NotEqual, Contains
}

public abstract record QueryNode;
public sealed record QueryGroup(bool All, IReadOnlyList<QueryNode> Children) : QueryNode;
public sealed record QueryCondition(int Column, ComparisonOperator Operator, object Literal,
    int Start, int Length) : QueryNode;

public sealed record QueryError(string Message, int Start, int Length);
public sealed record QueryResult(QueryNode? Root, QueryError? Error);
public sealed record SortKey(int Column, bool Descending);
public sealed record SearchSuggestion(string Label, string Insertion, int Start, int Length,
    int? CaretOffset = null);
