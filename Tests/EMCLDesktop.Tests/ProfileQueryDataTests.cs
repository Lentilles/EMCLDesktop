using EMCL.Core.Objects;
using EMCL.Core.Values;
using EMCLDesktop.Services;
using EMCLDesktop.Services.TableQuery;
using Xunit;

namespace EMCLDesktop.Tests;

public class ProfileQueryDataTests
{
    [Fact]
    public void Build_PreservesCaptureIdentityAndDistinguishesMissingValues()
    {
        var captures = DlmsValue.Array(Capture(1, 2), Capture(1, 3));
        var buffer = DlmsValue.Array(
            DlmsValue.Structure(DlmsValue.Null, DlmsValue.Number(DlmsType.UInt8, 2)),
            DlmsValue.Structure(new DlmsValue(DlmsType.UInt64, ulong.MaxValue)),
            DlmsValue.Structure(DlmsValue.Number(DlmsType.Int16, 10), new DlmsValue(DlmsType.Utf8String, "текст"),
                new DlmsValue(DlmsType.Boolean, true)));

        var table = ProfileGenericTableBuilder.Build(captures, buffer, []);

        Assert.Equal([1, 2, 3], table.Columns.Select(column => column.Descriptor.Number));
        Assert.Equal(table.Columns[0].Obis, table.Columns[1].Obis);
        Assert.NotEqual(table.Columns[0].Capture, table.Columns[1].Capture);
        Assert.Null(table.Columns[2].Capture);
        Assert.Null(table.Columns[2].Descriptor.Obis);
        Assert.Equal([ColumnType.Number, ColumnType.Mixed, ColumnType.Boolean],
            table.Columns.Select(column => column.Descriptor.Type));
        Assert.Null(table.Rows[0].Cells[0].QueryValue);
        Assert.Null(table.Rows[1].Cells[1].QueryValue);
        Assert.Equal("—", table.Rows[1].Cells[1].Value);
        Assert.Equal((decimal)ulong.MaxValue, table.Rows[1].Cells[0].QueryValue);
        Assert.Equal("10\n0x000A", table.Rows[2].Cells[0].DisplayText);
    }

    [Fact]
    public void Build_UsesTypedDatesAndKeepsSpecialFieldsVisible()
    {
        var clock = DlmsValue.Octets(Convert.FromHexString("07EA0B090110141EFF800000"));
        var instant = new DateTimeOffset(2026, 11, 9, 16, 20, 30, TimeSpan.FromHours(3));
        var buffer = DlmsValue.Array(DlmsValue.Structure(clock,
            CosemDateTime.FromDateTimeOffset(instant).ToValue(),
            new DlmsValue(DlmsType.Date, Convert.FromHexString("07EA0B0901")),
            new DlmsValue(DlmsType.Time, Convert.FromHexString("10141E0A")),
            new DlmsValue(DlmsType.Date, Convert.FromHexString("07EA0BFEFF"))));

        var table = ProfileGenericTableBuilder.Build(DlmsValue.Array(Capture(CosemClassIds.Clock, 2)), buffer, []);
        var cells = table.Rows[0].Cells;

        Assert.Equal(new DateTimeOffset(2026, 11, 9, 16, 20, 30, TimeSpan.Zero), cells[0].QueryValue);
        Assert.Equal(instant, cells[1].QueryValue);
        Assert.Equal(new DateOnly(2026, 11, 9), cells[2].QueryValue);
        Assert.Equal(new TimeOnly(16, 20, 30, 100), cells[3].QueryValue);
        Assert.Null(cells[4].QueryValue);
        Assert.Equal("07EA0BFEFF", cells[4].Value);
        Assert.Contains("2026-11-09", cells[0].DisplayText);
        table.Columns[0].OctetFormat = OctetStringFormat.Hex;
        Assert.Equal("07EA0B090110141EFF800000", cells[0].DisplayText);
        Assert.Same(clock, cells[0].Source);
    }

    private static DlmsValue Capture(ushort classId, int attribute) => DlmsValue.Structure(
        DlmsValue.Number(DlmsType.UInt16, classId), DlmsValue.Octets([0, 0, 1, 0, 0, 255]),
        DlmsValue.Number(DlmsType.Int8, attribute), DlmsValue.Number(DlmsType.UInt16, 0));
}
