using EMCL.Core.Values;
using EMCLDesktop.Services;
using EMCLDesktop.ViewModels;
using Xunit;

namespace EMCLDesktop.Tests;

public class ProfileTableQueryTests
{
    [Fact]
    public void FilterSortAndPage_UsesWholeBufferAndPreservesRowNumbers()
    {
        var buffer = DlmsValue.Array(Enumerable.Range(1, 150).Select(i => DlmsValue.Structure(
            DlmsValue.Number(DlmsType.UInt16, i),
            DlmsValue.Number(DlmsType.UInt16, i % 2 == 0 ? 255 : 195),
            new DlmsValue(DlmsType.Utf8String, i <= 137 ? "Авария" : "Норма"))).ToArray());
        var table = ProfileGenericTableBuilder.Build(DlmsValue.Array(), buffer, []);
        table.SelectPage(2);
        Search(table, """([2] > 250 | [2] < 200) & [3] contains("авария")""");
        Assert.Equal(1, table.CurrentPage);
        Assert.Equal(150, table.TotalRowCount);
        Assert.Equal(137, table.RowCount);
        table.ToggleSort(2, false);
        table.ToggleSort(1, true);
        table.ToggleSort(1, true);
        Assert.Equal("↑ 1", table.Columns[1].SortLabel);
        Assert.Equal("↓ 2", table.Columns[0].SortLabel);
        Assert.Equal(137, table.Rows[0].Number);
        table.SelectPage(2);
        Assert.Equal(37, table.Rows.Count);
        Assert.Equal(74, table.Rows[0].Number);
        Assert.Equal(2, table.Rows[^1].Number);
        table.SelectPage(0);
        table.SelectPage(3);
        Assert.Equal(2, table.CurrentPage);
        Assert.NotNull(table.Validate("[2] > \"текст\"").Error);
        Assert.Equal(37, table.Rows.Count);
        Search(table, "[1] = 101");
        Assert.Equal(101, Assert.Single(table.Rows).Number);
        Search(table, "[1] > 150");
        Assert.Empty(table.Rows);
        Assert.Equal("Строк нет", table.PageRange);
        Search(table, "");
        Assert.Equal(150, table.RowCount);
        table.ToggleSort(1, true);
        Assert.Equal(1, table.Rows[0].Number);
        table.ToggleSort(2, false);
        table.ToggleSort(2, false);
        Assert.Equal(2, table.Rows[1].Number);
    }

    [Fact]
    public void Sort_UsesNumericOrderAndKeepsMissingLast()
    {
        var table = Build(DlmsValue.Number(DlmsType.UInt8, 10), DlmsValue.Null,
            DlmsValue.Number(DlmsType.UInt8, 2), new DlmsValue(DlmsType.UInt64, ulong.MaxValue),
            new DlmsValue(DlmsType.Float64, 2.5));
        table.ToggleSort(1, false);
        Assert.Equal([3, 5, 1, 4, 2], table.Rows.Select(row => row.Number));
        table.ToggleSort(1, false);
        Assert.Equal([4, 1, 5, 3, 2], table.Rows.Select(row => row.Number));
        Search(table, "[1] != 2 & [1] < 18446744073709551615");
        Assert.Equal([1, 5], table.Rows.Select(row => row.Number));
    }

    [Fact]
    public void Contains_UpdatesWhenEncodingChanges()
    {
        var table = Build(DlmsValue.Octets([0xDF]));
        Search(table, """[1] contains("я")""");
        Assert.Empty(table.Rows);
        table.Columns[0].OctetFormat = OctetStringFormat.ReadOptions.Single(format => format.Label == "Windows-1251");
        Assert.Single(table.Rows);
        table.Columns[0].OctetFormat = OctetStringFormat.Hex;
        Assert.Empty(table.Rows);
    }

    [Fact]
    public void DateComparison_UsesInstantAndValidatesInput()
    {
        var instant = new DateTimeOffset(2026, 11, 9, 16, 20, 30, TimeSpan.FromHours(3));
        var table = Build(CosemDateTime.FromDateTimeOffset(instant).ToValue());
        Search(table, """[1] = "2026-11-09 13:20:30" """);
        Assert.Single(table.Rows);
        Search(table, """[1] = "2026-11-09T13:20:30Z" """);
        Assert.Single(table.Rows);
        Assert.NotNull(table.Validate("""[1] > "2026-02-31" """).Error);
    }

    [Fact]
    public void RestoreSettings_ChecksCaptureOrderAndUsesNewRows()
    {
        static DlmsValue Capture(int attribute) => DlmsValue.Structure(
            DlmsValue.Number(DlmsType.UInt16, 1), DlmsValue.Octets([0, 0, 1, 0, 0, 255]),
            DlmsValue.Number(DlmsType.Int8, attribute), DlmsValue.Number(DlmsType.UInt16, 0));
        var captures = DlmsValue.Array(Capture(2), Capture(3));
        var original = ProfileGenericTableBuilder.Build(captures, DlmsValue.Array(), []);
        Search(original, "[1] > 2");
        original.ToggleSort(2, false);
        var settings = original.CaptureSettings();
        var buffer = DlmsValue.Array(DlmsValue.Structure(DlmsValue.Number(DlmsType.UInt8, 1)),
            DlmsValue.Structure(DlmsValue.Number(DlmsType.UInt8, 3)));
        var updated = ProfileGenericTableBuilder.Build(captures, buffer, []);
        updated.RestoreSettings(settings);
        Assert.Equal(2, Assert.Single(updated.Rows).Number);
        Assert.Equal("↑ 1", updated.Columns[1].SortLabel);
        var changed = ProfileGenericTableBuilder.Build(DlmsValue.Array(Capture(3), Capture(2)), buffer, []);
        changed.RestoreSettings(settings);
        Assert.Equal(2, changed.RowCount);
        Assert.Empty(changed.Expression);
        Assert.Empty(changed.Columns[1].SortLabel);
    }

    private static ProfileTableViewModel Build(params DlmsValue[] cells) =>
        ProfileGenericTableBuilder.Build(DlmsValue.Array(),
            DlmsValue.Array(cells.Select(cell => DlmsValue.Structure(cell)).ToArray()), []);

    private static void Search(ProfileTableViewModel table, string text)
    {
        var result = table.Validate(text);
        Assert.Null(result.Error);
        table.Apply(text, result.Root);
    }
}
