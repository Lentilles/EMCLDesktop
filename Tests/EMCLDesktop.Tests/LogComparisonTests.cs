using EMCL.Core.Codecs;
using EMCL.Core.Operations;
using EMCL.Framing;
using EMCL.Framing.Hdlc.Frames;
using EMCL.Protocol.Acse;
using EMCL.Protocol.Apdu;
using EMCLDesktop.Services.PacketInspection;
using EMCLDesktop.ViewModels;
using Xunit;
using static EMCLDesktop.Tests.PacketTestData;

namespace EMCLDesktop.Tests;

public sealed class LogComparisonTests
{
    private const string Request = "C001C100030100200700FF0200";
    private const string Reply = "C401C1001208FD";
    private const string OtherRequest = "C001C1000301001F0700FF0200";
    private const string Exchange = Request + "\n" + Reply;

    private static LogComparison Compare(string left, string right) =>
        LogComparison.Compare(ParsedLog.Parse(left, 5000, default), ParsedLog.Parse(right, 5000, default));

    [Fact]
    public void HdlcNegotiation_ComparesProposalAndEffectiveLimitsInClientDirections()
    {
        string snrm = LinkFrame(new(1024, 2030, 1, 4), false);
        string ua = LinkFrame(new(512, 256, 1, 1), true);
        var result = Compare($"{snrm}\n{ua}", $"{snrm}\n{LinkFrame(new(512, 128), true)}");
        var proposal = result.Pairs[0];
        var response = result.Pairs[1];
        Assert.True(proposal.CanCompareFields);
        Assert.True(response.CanCompareFields);
        var requested = PacketDifferences.Fields(proposal).Single(field => field.Name == "maxTx");
        Assert.Equal("1024", requested.Left);
        Assert.Contains("Клиент", requested.Description);
        var fields = PacketDifferences.Fields(response).ToDictionary(field => field.Name);
        Assert.Equal("512", fields["maxTx"].Left);
        Assert.Equal("256", fields["Итог MAX TX"].Left);
        Assert.Equal("128", fields["Итог MAX TX"].Right);
        Assert.True(fields["Итог MAX TX"].Changed);
        Assert.Equal("512", fields["Итог MAX RX"].Left);
        Assert.False(fields["Итог MAX RX"].Changed);
        Assert.Equal("1", fields["Итог окна RX"].Left);
        Assert.False(PacketDifferences.FieldsMatch(response.Left!.Packet, response.Right!.Packet));
    }

    [Fact]
    public void HdlcNegotiation_EmptyFramesUseDefaults_StandaloneUaDoesNotInventProposal()
    {
        string snrm = LinkFrame(null, false);
        string ua = LinkFrame(null, true);
        var response = Compare($"{snrm}\n{ua}", $"{snrm}\n{ua}").Pairs[1];
        Assert.Equal("128", PacketDifferences.Fields(response).Single(f => f.Name == "Итог MAX TX").Left);
        var standalone = Assert.Single(Compare(ua, ua).Pairs);
        Assert.DoesNotContain(PacketDifferences.Fields(standalone), field => field.Name.StartsWith("Итог"));
        Assert.Contains("SNRM", standalone.Left!.Packet.Diagnostic);
    }

    [Fact]
    public void HdlcNegotiation_ParameterPresentOnOneSideIsHighlighted()
    {
        var pair = Assert.Single(Compare(LinkFrame(null, false), LinkFrame(new(256, 512), false)).Pairs);
        var maxTx = PacketDifferences.Fields(pair).Single(field => field.Name == "maxTx");
        Assert.Null(maxTx.Left);
        Assert.Equal("256", maxTx.Right);
        Assert.True(maxTx.Changed);
    }

    private static string LinkFrame(HdlcLinkParameters? parameters, bool response) =>
        FormatHex(CreateHdlcFrame(HdlcNegotiation.CreateSnrmInformation(parameters).ToArray(),
            rx: response, control: response ? HdlcControl.Ua : HdlcControl.Snrm));

    [Fact]
    public void Association_UsesNestedInitiateFieldsFromInspector()
    {
        var codec = new ApduCodec();
        string Response(ushort limit) => FormatHex(codec.EncodeBytes(AcseApdu.Aare(
            codec.EncodeBytes(new InitiateResponse(null, DlmsNegotiation.Version6, (uint)DlmsConformance.Get, limit)))));
        var pair = Assert.Single(Compare(Response(1024), Response(512)).Pairs);
        Assert.True(pair.CanCompareFields);
        var fields = PacketDifferences.Fields(pair).ToDictionary(field => field.Name);
        Assert.Contains("Get", fields["Conformance"].Left);
        Assert.Equal("1024", fields["Max receive PDU size"].Left);
        Assert.True(fields["Max receive PDU size"].Changed);
        Assert.Equal("0x0007", fields["VAA name"].Left);
    }

    [Fact]
    public void Compare_IgnoresTransportAndInvokeIdInFieldsButShowsWireChanges()
    {
        var changed = Exchange.Replace("C1", "C2");
        var result = Compare(Exchange, changed);

        Assert.All(result.Pairs, pair =>
        {
            Assert.True(pair.IsPaired);
            Assert.False(pair.BytesMatch);
            Assert.All(PacketDifferences.Fields(pair), field => Assert.False(field.Changed));
            Assert.Single(PacketDifferences.Bytes(pair), item => item.Changed);
        });
    }

    [Fact]
    public void Compare_ReportsDistinctResultCodes()
    {
        var reply = Assert.Single(Compare("C401C10103", "C401C10104").Pairs);
        Assert.Equal(CosemResultCode.ReadWriteDenied, reply.Left!.Packet.ResultCode);
        Assert.Equal(CosemResultCode.ObjectUndefined, reply.Right!.Packet.ResultCode);
        Assert.Equal("Результат", Assert.Single(PacketDifferences.Fields(reply), f => f.Changed).Name);
    }

    [Fact]
    public void Compare_MissingRequestDoesNotShiftSubsequentPackets()
    {
        var result = Compare($"{OtherRequest}\n{Reply}\n{Exchange}", Exchange);

        Assert.Equal(4, result.Pairs.Count);
        Assert.All(result.Pairs.Take(2), pair => Assert.Null(pair.Right));
        Assert.All(result.Pairs.Skip(2), pair => Assert.True(pair.BytesMatch));
    }

    [Fact]
    public void Compare_UnequalRepeatsAreAmbiguousBetweenAnchors()
    {
        var result = Compare($"{Exchange}\n{OtherRequest}\n{Reply}\n{Exchange}\n{Exchange}",
            $"{Exchange}\n{OtherRequest}\n{Reply}\n{Exchange}");

        Assert.All(result.Pairs.Take(4), pair => Assert.True(pair.IsPaired));
        Assert.All(result.Pairs.Skip(4), pair => Assert.True(pair.Ambiguous));
    }

    [Fact]
    public void Compare_SingleNestedValueChanged()
    {
        var pair = Assert.Single(Compare("C401C10002021101010211021103", "C401C10002021101010211021104").Pairs);

        var changed = Assert.Single(PacketDifferences.Fields(pair), field => field.Changed);
        Assert.Equal("Значение[1][1]", changed.Name);
    }

    [Fact]
    public void Compare_MultiblockValueComparedOnceAgainstNormalResponse()
    {
        var result = Compare($"{Request}\nC402C1000000000100021208\nC002C100000001\nC402C101000000020001FD", Exchange);

        Assert.Equal(2, result.Pairs.Count);
        var response = result.Pairs[1];
        Assert.True(response.IsPaired);
        Assert.All(PacketDifferences.Fields(response), field => Assert.False(field.Changed));
        Assert.False(response.BytesMatch);
        Assert.Equal("C402C1000000000100021208C002C100000001C402C101000000020001FD",
            Convert.ToHexString(response.Left!.Bytes));
    }

    [Fact]
    public void Compare_ByteInsertionPreservesMatchingTail()
    {
        var pair = Assert.Single(Compare("C401C10009050102030405", "C401C1000906010209030405").Pairs);
        var differences = PacketDifferences.Bytes(pair).Where(item => item.Changed).ToArray();

        Assert.Equal(2, differences.Length);
        Assert.Null(differences[1].Left);
        Assert.Equal((byte)9, differences[1].Right);
    }

    [Fact]
    public void Compare_HdlcChecksumChangesRemainVisible()
    {
        string left = FormatHex(CreateHdlcFrame([0xE6, 0xE6, 0, .. GetRequestApdu]));
        var request = GetRequestApdu.ToArray();
        request[2] = 0xC2;
        string right = FormatHex(CreateHdlcFrame([0xE6, 0xE6, 0, .. request], sequence: 1));
        var pair = Assert.Single(Compare(left, right).Pairs);

        Assert.All(PacketDifferences.Fields(pair), field => Assert.False(field.Changed));
        Assert.Contains(PacketDifferences.Bytes(pair).TakeLast(3), item => item.Changed);
    }

    [Fact]
    public void Parse_ReportsIgnoredLinesAndPacketLimitSeparately()
    {
        var result = ParsedLog.Parse($"header\n{Exchange}", 1, default);
        Assert.Equal(2, result.TotalPackets);
        Assert.Equal(1, result.IgnoredLines);
        Assert.Single(result.Packets);
    }

    [Fact]
    public async Task Objects_GroupRequestsAndResponsesByObis_AndKeepPacketSelection()
    {
        using var vm = new LogComparisonViewModel
        {
            LeftText = $"{Exchange}\n{OtherRequest}\n{Reply}",
            RightText = $"{Request}\nC401C1001208FE",
            ShowBytes = true,
            ShowObjects = true
        };
        await vm.CompareCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.Objects.Count);
        Assert.Equal("1.0.32.7.0.255", vm.SelectedObject!.Obis);
        Assert.Equal("Только слева", vm.Objects[1].Status);
        Assert.False(vm.ShowPacketBytes);
        var changed = Assert.Single(vm.Fields, field => field.Changed);
        Assert.Contains("Атрибут 2", changed.Name);
        Assert.Contains("2301", changed.Left);
        Assert.Contains("2302", changed.Right);
        vm.SelectedObject = vm.Objects[1];
        Assert.All(vm.Fields, field => Assert.Null(field.Right));
        vm.ShowObjects = false;
        Assert.True(vm.ShowPacketBytes);
        Assert.NotEmpty(vm.ByteRows);
        vm.LeftText = "";
        Assert.Empty(vm.Objects);
        Assert.Null(vm.SelectedObject);
    }

    [Fact]
    public void Objects_CompareExchangesIndependentlyOfOtherObjectOrder()
    {
        var other = $"{OtherRequest}\n{Reply}";
        var comparison = Compare($"{Exchange}\n{other}", $"{other}\n{Exchange}");
        var objects = ObjectComparison.Create(comparison, default);
        Assert.Equal(2, objects.Rows.Count);
        Assert.All(objects.Rows, row => Assert.False(row.Changed));
    }

    [Fact]
    public void Objects_MatchAssociationEntriesByObis_AndReportInvalidEntries()
    {
        const string request = "C001C1000F0000280000FF0200";
        const string first = "0204120003110009060100010800FF020201000100";
        const string second = "0204120003110009060100020800FF020201000100";
        const string third = "0204120003110009060100030800FF020201000100";
        var result = Compare($"{request}\nC401C1000103{first}{second}00",
            $"{request}\nC401C1000103{second}{first.Replace("1100", "1101")}{third}");
        var objects = ObjectComparison.Create(result, default);

        Assert.Equal(1, objects.InvalidLeft);
        Assert.Equal(0, objects.InvalidRight);
        Assert.Equal("Совпадает", objects.Rows.Single(row => row.Obis == "1.0.2.8.0.255").Status);
        Assert.Equal("Только справа", objects.Rows.Single(row => row.Obis == "1.0.3.8.0.255").Status);
        var changed = objects.Rows.Single(row => row.Obis == "1.0.1.8.0.255");
        Assert.Contains("Register", changed.Left);
        Assert.Equal("Версия", Assert.Single(changed.Details(), item => item.Changed).Name);
    }

    [Fact]
    public async Task Comparison_OrdersHdlcFieldsAndSelectsBytesInBothDirections()
    {
        string snrm = LinkFrame(new(1024, 2030), false);
        using var vm = new LogComparisonViewModel
        {
            LeftText = $"{snrm}\n{LinkFrame(new(512, 256), true)}",
            RightText = $"{snrm}\n{LinkFrame(new(512, 128), true)}"
        };
        await vm.CompareCommand.ExecuteAsync(null);
        vm.SelectedRow = vm.Rows[1];
        Assert.True(vm.ShowBoth);
        var wire = vm.Fields.Where(field => field.LeftField is not null).ToArray();
        Assert.Equal(wire.OrderBy(field => field.LeftOffset), wire);
        var field = Assert.Single(wire, item => item.Name == "maxRx");
        vm.SelectedField = field;
        var cells = vm.ByteRows.SelectMany(row => row.Cells).ToArray();
        Assert.Equal(4, cells.Count(cell => cell.Left?.IsHighlighted == true));
        Assert.Equal(4, cells.Count(cell => cell.Right?.IsHighlighted == true));
        var fcs = cells.First(cell => cell.Right?.Owner?.Field.Name == "FCS");
        vm.SelectByte(fcs.Right);
        Assert.Equal("FCS", vm.SelectedField?.Name);
        Assert.True(fcs.Left!.IsHighlighted);
        Assert.False(cells.First(cell => cell.Left?.Owner?.Field.Name == "maxRx").Left!.IsHighlighted);
    }

    [Fact]
    public async Task Comparison_MapsAssembledValueAroundGetNextRequest()
    {
        using var vm = new LogComparisonViewModel
        {
            LeftText = $"{Request}\nC402C1000000000100021208\nC002C100000001\nC402C101000000020001FD",
            RightText = Exchange
        };
        await vm.CompareCommand.ExecuteAsync(null);
        vm.SelectedRow = vm.Rows[1];
        vm.SelectedField = Assert.Single(vm.Fields, field => field.Name == "Собранное значение");
        var cells = vm.ByteRows.SelectMany(row => row.Cells).ToArray();
        Assert.Equal(new[] { 10, 11, 29 }, cells.Where(cell => cell.Left?.IsHighlighted == true).Select(cell => cell.Left!.Offset));
        Assert.Equal(new[] { 4, 5, 6 }, cells.Where(cell => cell.Right?.IsHighlighted == true).Select(cell => cell.Right!.Offset));
        var last = cells.Single(cell => cell.Left?.Offset == 29);
        vm.SelectByte(last.Left);
        Assert.Equal("Значение", vm.SelectedField?.Name);
        Assert.Equal(new[] { 11, 29 }, cells.Where(cell => cell.Left?.IsHighlighted == true).Select(cell => cell.Left!.Offset));
    }

    [Fact]
    public async Task Comparison_SelectionNavigatesToFieldOnLaterPage()
    {
        string value = "C401C1000982012C" + new string('A', 600);
        using var vm = new LogComparisonViewModel { LeftText = value, RightText = value };
        await vm.CompareCommand.ExecuteAsync(null);
        var field = Assert.Single(vm.Fields, item => item.Name == "Значение");
        vm.SelectedField = field;
        Assert.True(vm.CanGoForward);
        vm.NextPageCommand.Execute(null);
        Assert.All(vm.ByteRows.SelectMany(row => row.Cells), cell => Assert.True(cell.Left!.IsHighlighted));
        vm.SelectedField = vm.Fields.Single(item => item.Name == "APDU tag");
        Assert.False(vm.CanGoBack);
        Assert.True(vm.ByteRows[0].Cells[0].Left!.IsHighlighted);
    }

    [Fact]
    public async Task Compare_SwitchingModesPreservesSelectionAndEditingClearsOldResults()
    {
        using var vm = new LogComparisonViewModel { LeftText = Exchange, RightText = Exchange };
        await vm.CompareCommand.ExecuteAsync(null);
        vm.SelectedRow = vm.Rows[1];
        var selected = vm.SelectedRow;
        vm.ShowBytes = true;
        Assert.Same(selected, vm.SelectedRow);
        Assert.NotEmpty(vm.ByteRows);
        vm.ShowBytes = false;
        Assert.Same(selected, vm.SelectedRow);
        Assert.NotEmpty(vm.Fields);

        vm.LeftText = OtherRequest;
        Assert.Empty(vm.Rows);
        Assert.Null(vm.SelectedRow);
        Assert.Equal(Exchange, vm.RightText);
    }

    [Fact]
    public async Task Compare_CancelledByNewInputDoesNotPublishStaleResults()
    {
        using var vm = new LogComparisonViewModel
        {
            LeftText = string.Concat(Enumerable.Repeat(Exchange + "\n", 5000)),
            RightText = Exchange
        };
        var task = vm.CompareCommand.ExecuteAsync(null);
        vm.LeftText = Request;
        await task;
        Assert.Empty(vm.Rows);
        Assert.False(vm.IsComparing);
    }

    [Fact]
    public async Task DifferencesOnly_FollowsComparisonModeAndRestoresHiddenPackets()
    {
        using var vm = new LogComparisonViewModel
        {
            LeftText = Exchange, RightText = Exchange.Replace("C1", "C2"), DifferencesOnly = true
        };
        await vm.CompareCommand.ExecuteAsync(null);
        Assert.Empty(vm.Rows);
        Assert.Null(vm.SelectedRow);
        Assert.Equal("Различий нет.", vm.VisibleStatus);
        vm.ShowBytes = true;
        Assert.Equal(2, vm.Rows.Count);
        Assert.NotEmpty(vm.ByteRows);
        vm.ShowBytes = false;
        Assert.Empty(vm.ByteRows);
        vm.DifferencesOnly = false;
        Assert.Equal(2, vm.Rows.Count);
        Assert.NotEmpty(vm.Fields);
    }

    [Fact]
    public async Task DifferencesOnly_KeepsUnpairedPacketsAndObjectsAndFiltersDetails()
    {
        using var vm = new LogComparisonViewModel
        {
            LeftText = $"{Exchange}\n{OtherRequest}\n{Reply}", RightText = Exchange
        };
        await vm.CompareCommand.ExecuteAsync(null);
        var selected = vm.SelectedRow = vm.Rows[2];
        vm.DifferencesOnly = true;
        Assert.Same(selected, vm.SelectedRow);
        Assert.Equal(2, vm.Rows.Count);
        Assert.All(vm.Rows, row => Assert.True(row.Changed));
        vm.ShowObjects = true;
        Assert.Equal("Только слева", Assert.Single(vm.Objects).Status);
        Assert.NotEmpty(vm.Fields);
        Assert.All(vm.Fields, field => Assert.True(field.Changed));
        vm.DifferencesOnly = false;
        Assert.Equal(2, vm.Objects.Count);
        Assert.Equal(4, vm.Rows.Count);
    }

    [Fact]
    public async Task DifferencesOnly_CompactsBytePagesWithoutRenumberingOffsets()
    {
        string value = "C401C1000982012C" + new string('A', 600);
        using var vm = new LogComparisonViewModel { LeftText = value, RightText = value[..^2] + "BB" };
        await vm.CompareCommand.ExecuteAsync(null);
        vm.DifferencesOnly = true;
        var row = Assert.Single(vm.ByteRows);
        Assert.Equal("000130", row.LeftOffset);
        Assert.Equal(307, Assert.Single(row.Cells, cell => cell.Changed).Left!.Offset);
        Assert.False(vm.CanGoForward);
        Assert.NotEmpty(vm.Fields);
        Assert.All(vm.Fields, field => Assert.True(field.Changed));
        vm.DifferencesOnly = false;
        Assert.True(vm.CanGoForward);
        Assert.Equal("000000", vm.ByteRows[0].LeftOffset);
    }

    [Fact]
    public async Task PacketSearch_WrapsAndSkipsRowsHiddenByDifferencesOnly()
    {
        using var vm = new LogComparisonViewModel
        {
            LeftText = $"{Exchange}\n{OtherRequest}\n{Reply}", RightText = Exchange
        };
        await vm.CompareCommand.ExecuteAsync(null);
        vm.SearchText = "get REQUEST";
        Assert.True(vm.FindPacket());
        Assert.Same(vm.Rows[0], vm.SelectedRow);
        Assert.True(vm.FindPacket());
        Assert.Same(vm.Rows[2], vm.SelectedRow);
        Assert.True(vm.FindPacket());
        Assert.Same(vm.Rows[0], vm.SelectedRow);
        Assert.True(vm.FindPacket(backwards: true));
        Assert.Same(vm.Rows[2], vm.SelectedRow);

        vm.SearchText = "1.0.32.7.0.255";
        Assert.True(vm.FindPacket());
        vm.DifferencesOnly = true;
        Assert.Empty(vm.SearchStatus);
        Assert.False(vm.FindPacket());
        Assert.Equal("Совпадений нет.", vm.SearchStatus);
    }

    [Fact]
    public async Task PacketSearch_FindsRightHandHexAndDecodedValues()
    {
        using var vm = new LogComparisonViewModel { LeftText = Exchange, RightText = Request + "\nC401C1001208FE" };
        await vm.CompareCommand.ExecuteAsync(null);
        foreach (var query in new[] { "12 08 fe", "2302", "2301", "№ 2" })
        {
            vm.SearchText = query;
            Assert.True(vm.FindPacket(), query);
            Assert.Same(vm.Rows[1], vm.SelectedRow);
        }
        vm.LeftText = "";
        Assert.Empty(vm.SearchStatus);
        Assert.False(vm.FindPacket());
    }
}
