namespace EMCLDesktop.Services.TableQuery;

public static class RowFilter
{
    public static bool Matches(QueryNode node, IReadOnlyList<IQueryCell> cells)
    {
        if (node is QueryCondition condition)
            return condition.Column > 0 && condition.Column <= cells.Count &&
                   ValueComparison.Matches(cells[condition.Column - 1], condition);

        var group = (QueryGroup)node;
        foreach (var child in group.Children)
        {
            if (Matches(child, cells) != group.All) return !group.All;
        }
        return group.All;
    }

    public static bool UsesDisplayText(QueryNode? node, int column) => node switch
    {
        QueryCondition condition => condition.Column == column && condition.Operator == ComparisonOperator.Contains,
        QueryGroup group => group.Children.Any(child => UsesDisplayText(child, column)),
        _ => false
    };
}
