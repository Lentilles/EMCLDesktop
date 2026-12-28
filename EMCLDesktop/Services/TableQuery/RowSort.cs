namespace EMCLDesktop.Services.TableQuery;

public static class RowSort
{
    public static IReadOnlyList<TRow> Sort<TRow>(IReadOnlyList<TRow> rows,
        IReadOnlyList<SortKey> keys, Func<TRow, IReadOnlyList<IQueryCell>> cells)
    {
        if (keys.Count == 0) return rows;
        var order = Enumerable.Range(0, rows.Count).ToArray();
        Array.Sort(order, (left, right) =>
        {
            var a = cells(rows[left]);
            var b = cells(rows[right]);
            foreach (var key in keys)
            {
                var first = key.Column <= a.Count ? a[key.Column - 1].QueryValue : null;
                var second = key.Column <= b.Count ? b[key.Column - 1].QueryValue : null;
                int comparison = ValueComparison.Compare(first, second, key.Descending);
                if (comparison != 0) return comparison;
            }
            return left.CompareTo(right);
        });
        return order.Select(index => rows[index]).ToArray();
    }
}
