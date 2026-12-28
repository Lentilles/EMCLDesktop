using EMCLDesktop.Services.TableQuery;
using Xunit;

namespace EMCLDesktop.Tests;

public class TableQueryParserTests
{
    private static readonly QueryColumn[] Columns =
    [
        new(1, "Ток", "1.0.1.8.0.255", ColumnType.Number),
        new(2, "Напряжение", "1.0.1.8.0.255", ColumnType.Number),
        new(3, "Событие", null, ColumnType.Text)
    ];

    [Fact]
    public void Parse_NestedGroups_RespectsPrecedenceAndQuotedOperators()
    {
        var result = ExpressionParser.Parse(
            """([2] > 250 | [2] < 200) & ([3] contains("a\"&|b") | [1] = -2.5 & [2] != 0)""", Columns);

        Assert.Null(result.Error);
        var root = Assert.IsType<QueryGroup>(result.Root);
        Assert.True(root.All);
        Assert.False(Assert.IsType<QueryGroup>(root.Children[0]).All);
        var second = Assert.IsType<QueryGroup>(root.Children[1]);
        Assert.False(second.All);
        var contains = Assert.IsType<QueryCondition>(second.Children[0]);
        Assert.Equal(ComparisonOperator.Contains, contains.Operator);
        Assert.Equal("a\"&|b", contains.Literal);
        var nested = Assert.IsType<QueryGroup>(second.Children[1]);
        Assert.True(nested.All);
        Assert.Equal(-2.5m, Assert.IsType<QueryCondition>(nested.Children[0]).Literal);
        Assert.Equal(ComparisonOperator.NotEqual, Assert.IsType<QueryCondition>(nested.Children[1]).Operator);
    }

    [Theory]
    [InlineData("[0] = 1", 1)]
    [InlineData("[4] = 1", 0)]
    [InlineData("[1] = 1 |", 9)]
    [InlineData("([2] > 1", 8)]
    [InlineData("[3] contains(\"x)", 13)]
    [InlineData("[2] = 1e9999", 6)]
    [InlineData("[1] = 0 & [3] = \"\\q\"", 17)]
    public void Parse_InvalidExpression_ReportsLocation(string text, int start)
    {
        var result = ExpressionParser.Parse(text, Columns);
        Assert.Null(result.Root);
        var error = Assert.IsType<QueryError>(result.Error);
        Assert.Equal(start, error.Start);
        Assert.InRange(error.Length, 0, text.Length - start);
    }

    [Fact]
    public void Parse_EmptyOrTooDeep_HandlesBothWithoutRecursingIndefinitely()
    {
        Assert.Equal(new QueryResult(null, null), ExpressionParser.Parse("  ", Columns));
        Assert.NotNull(ExpressionParser.Parse(new string('(', 10000), Columns).Error);
    }

    [Fact]
    public void Suggestions_RepeatedObis_ReplacesOnlySelectedColumnInMiddle()
    {
        const string text = """[3] contains("a|b") & (1.0.1.8.0.255 > 10)""";
        var suggestions = SearchSuggestions.Get(text, text.IndexOf("1.0", StringComparison.Ordinal) + 4, Columns);
        Assert.Equal(["[1]", "[2]"], suggestions.Select(item => item.Insertion));
        Assert.Contains("Напряжение", suggestions[1].Label);
        var selected = suggestions[1];
        Assert.Equal("""[3] contains("a|b") & ([2] > 10)""",
            text.Remove(selected.Start, selected.Length).Insert(selected.Start, selected.Insertion));
    }

    [Fact]
    public void Suggestions_InsideLiteralOrOperator_FollowsCaretContext()
    {
        const string literal = """[3] contains("a|b""";
        Assert.Empty(SearchSuggestions.Get(literal, literal.Length, Columns));
        Assert.Equal("[3]", Assert.Single(SearchSuggestions.Get("соб", 3, Columns)).Insertion);
        var op = Assert.Single(SearchSuggestions.Get("[3] con", 7, Columns));
        Assert.Equal("contains(\"\")", op.Insertion);
        Assert.Equal("contains(\"".Length, op.CaretOffset);
        Assert.Equal(4, op.Start);
        Assert.Equal(3, op.Length);
    }
}
