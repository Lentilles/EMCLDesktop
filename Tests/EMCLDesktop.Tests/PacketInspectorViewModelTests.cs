using EMCL.Core.Codecs;
using EMCL.Core.Values;
using EMCL.Protocol.Apdu;
using EMCL.Protocol.Axdr;
using EMCLDesktop.Services;
using EMCLDesktop.Services.PacketInspection;
using EMCLDesktop.ViewModels;
using Xunit;
using static EMCLDesktop.Tests.PacketTestData;

namespace EMCLDesktop.Tests;

public class PacketInspectorViewModelTests
{
    private static readonly byte[] AssociationObjectListGet = Convert.FromHexString("C001C1000F0000280000FF0200");

    [Fact]
    public async Task SwitchingTraceAndClearingPackets_PreserveOtherInspectorAndText()
    {
        var first = new DiagnosticTrace();
        var second = new DiagnosticTrace();
        first.LogBytes("TCP", "TX", GetRequestApdu);
        second.LogBytes("TCP", "RX", GetResponseApdu);
        using var inspector = new PacketInspectorViewModel(first) { SourceIndex = 1 };
        inspector.InputText = $"TX: {FormatHex(GetRequestApdu)}";
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);
        var textPacket = Assert.Single(inspector.Packets);
        using var other = new PacketInspectorViewModel(first) { IsActive = true };
        inspector.SourceIndex = 0;
        inspector.ChangeTrace(second);
        inspector.IsActive = true;
        await WaitForPacketsAsync(inspector);
        await WaitForPacketsAsync(other);
        Assert.Equal(GetResponseApdu, Assert.Single(inspector.Packets).Packet.Bytes);
        Assert.Equal(GetRequestApdu, Assert.Single(other.Packets).Packet.Bytes);
        inspector.ClearLivePacketsCommand.Execute(null);
        Assert.Empty(inspector.Packets);
        Assert.Single(second.CapturesAfter(0));
        Assert.Single(other.Packets);
        inspector.SourceIndex = 1;
        Assert.Same(textPacket, inspector.SelectedPacket);
    }

    [Fact]
    public async Task LiveReset_SwitchingToTextDuringRefreshPreservesTextSelection()
    {
        var trace = new DiagnosticTrace();
        trace.LogBytes("TCP", "TX", GetRequestApdu);
        using var inspector = new PacketInspectorViewModel(trace) { SourceIndex = 1 };
        inspector.InputText = $"TX: {FormatHex(GetRequestApdu)}";
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);
        var textPacket = Assert.Single(inspector.Packets);
        inspector.SourceIndex = 0;
        inspector.IsActive = true;
        await WaitForPacketsAsync(inspector);

        // Switch after the live decode completes, before its selection is reconciled.
        inspector.Packets.CollectionChanged += (_, args) =>
        {
            if (args.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
                inspector.SourceIndex = 1;
        };
        trace.Clear();
        await inspector.RefreshLiveAsync();

        Assert.True(inspector.IsText);
        Assert.Same(textPacket, inspector.SelectedPacket);
    }

    private static async Task WaitForPacketsAsync(PacketInspectorViewModel viewModel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!viewModel.HasPackets)
        {
            await viewModel.RefreshLiveAsync();
            await Task.Delay(10, timeout.Token);
        }
    }

    [Fact]
    public async Task Search_FindsDecodedFieldsAndHex_AndWrapsInBothDirections()
    {
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace()) { SourceIndex = 1 };
        inspector.InputText = $"TX: {FormatHex(GetRequestApdu)}\nRX: {FormatHex(GetResponseApdu)}\nTX: {FormatHex(GetRequestApdu)}";
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);
        inspector.SearchText = "GET request";
        Assert.True(inspector.FindPacket());
        Assert.Same(inspector.Packets[0], inspector.SelectedPacket);
        Assert.True(inspector.FindPacket());
        Assert.Same(inspector.Packets[2], inspector.SelectedPacket);
        Assert.True(inspector.FindPacket());
        Assert.Same(inspector.Packets[0], inspector.SelectedPacket);
        Assert.True(inspector.FindPacket(backwards: true));
        Assert.Same(inspector.Packets[2], inspector.SelectedPacket);
        inspector.SearchText = "C4 01 C1";
        Assert.True(inspector.FindPacket());
        Assert.Same(inspector.Packets[1], inspector.SelectedPacket);
        inspector.SearchText = "совпадения не существует";
        Assert.False(inspector.FindPacket());
        Assert.Equal("Совпадений нет.", inspector.SearchStatus);
    }

    [Fact]
    public async Task AnalyzeTextCommand_ApduLog_PopulatesPacketsAndSelectsFirst()
    {
        // Arrange
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace());
        inspector.SourceIndex = 1;
        inspector.InputText = $"TX: {FormatHex(GetRequestApdu)}\nRX: {FormatHex(GetResponseApdu)}";

        // Act
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);

        // Assert
        Assert.Equal(2, inspector.Packets.Count);
        Assert.NotNull(inspector.SelectedPacket);
    }

    [Fact]
    public async Task AnalyzeTextCommand_SegmentedResponse_DrawsBranchesAtSourcesAndResult()
    {
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace()) { SourceIndex = 1 };
        byte[] response = [0xE6, 0xE7, 0, .. GetResponseApdu];
        inspector.InputText = string.Join('\n',
            $"TX: {FormatHex(CreateHdlcFrame([0xE6, 0xE6, 0, .. GetRequestApdu], control: 0x10))}",
            $"RX: {FormatHex(CreateHdlcFrame(response[..8], rx: true, segmented: true, control: 0x30))}",
            $"TX: {FormatHex(CreateHdlcFrame([], control: 0x31))}",
            $"RX: {FormatHex(CreateHdlcFrame(response[8..], rx: true, control: 0x32))}");

        await inspector.AnalyzeTextCommand.ExecuteAsync(null);

        var layout = inspector.AssemblyLayout;
        Assert.Equal(1, layout.LaneCount);
        Assert.Empty(layout.LinesAt(1));
        Assert.Equal(new PacketAssemblyLine(0, false, true, true), Assert.Single(layout.LinesAt(2)));
        Assert.Equal(new PacketAssemblyLine(0, true, true, false), Assert.Single(layout.LinesAt(3)));
        Assert.Equal(new PacketAssemblyLine(0, true, true, true), Assert.Single(layout.LinesAt(4)));
        Assert.Equal(new PacketAssemblyLine(0, true, false, true), Assert.Single(layout.LinesAt(5)));
        Assert.Equal(new long[] { 2, 4, 1 }, inspector.Packets[^1].Packet.RelatedPacketIds);
    }

    [Fact]
    public async Task SelectedField_SegmentedValue_ShowsNestedValuesWithoutExpandingThePacketTree()
    {
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace()) { SourceIndex = 1 };
        byte[] response = Convert.FromHexString("E6E700C401C10001010202090C07EA0B12030A00000000000006000003E8");
        inspector.InputText = $"RX: {FormatHex(CreateHdlcFrame(response[..15], rx: true, segmented: true, control: 0x30))}\n" +
                              $"RX: {FormatHex(CreateHdlcFrame(response[15..], rx: true, control: 0x32))}";
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);

        inspector.SelectedPacket = inspector.Packets[^1];

        Assert.EndsWith("Полный PDU · GET response", inspector.PacketTitle);
        Assert.Contains(inspector.Fields.Take(inspector.Fields.Count - 1), field => field.Field.Name == "DLMS");
        var sources = inspector.Fields[^1];
        Assert.Equal("Исходные пакеты: 2", sources.Label);
        Assert.False(sources.IsExpanded);
        Assert.Equal(new long[] { 1, 2 }, inspector.RelatedPackets.Select(packet => packet.Id));
        Assert.Equal("Полученное значение", inspector.SelectedField?.Field.Name);
        Assert.False(inspector.SelectedField!.IsExpanded);
        Assert.Collection(inspector.FieldPreview,
            row => Assert.Equal(new("Полученное значение · Array (1 элемент)", 0), row),
            row => Assert.Equal(new("[0] · Structure (2 элемента)", 1), row),
            row => Assert.Equal(new("[0] · OctetString (12 байт)", 2), row),
            row => Assert.Equal(new("HEX: 07EA0B12030A000000000000", 3, IsFormat: true), row),
            row => Assert.StartsWith("DLMS date-time: 2026-11-18 10:00:00", row.Text),
            row => Assert.Equal(new("[1] · UInt32: 1000 · 0x000003E8", 2), row));
        Assert.Equal(2, inspector.SelectedField.Field.Ranges.Count);

        var frameFlag = inspector.ByteRows.SelectMany(row => row.Bytes).First();
        Assert.Same(sources.Children[0], frameFlag.Owner);
        inspector.HoverByte(frameFlag);
        Assert.False(sources.IsExpanded);
        inspector.SelectByte(frameFlag);
        Assert.True(sources.IsExpanded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedPacket_AssociationResponse_ShowsObjectIdentities(bool segmented)
    {
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace()) { SourceIndex = 1 };
        var objects = DlmsValue.Array(AssociationObject(0, DlmsValue.Structure()), DlmsValue.Null, AssociationObject(2));
        byte[] encoded = new AxdrCodec().EncodeBytes(objects);
        byte[] response = [0xE6, 0xE7, 0, 0xC4, 1, 0xC1, 0, .. encoded];
        var lines = new List<string>
        {
            $"TX: {FormatHex(CreateHdlcFrame([0xE6, 0xE6, 0, .. AssociationObjectListGet], control: 0x10))}"
        };
        if (segmented)
        {
            lines.Add($"RX: {FormatHex(CreateHdlcFrame(response[..15], rx: true, segmented: true, control: 0x30))}");
            lines.Add($"RX: {FormatHex(CreateHdlcFrame(response[15..], rx: true, control: 0x32))}");
        }
        else
        {
            lines.Add($"RX: {FormatHex(CreateHdlcFrame(response, rx: true, control: 0x30))}");
        }
        inspector.InputText = string.Join('\n', lines);
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);

        inspector.SelectedPacket = inspector.Packets[^1];

        var field = Assert.IsType<InspectorFieldViewModel>(inspector.SelectedField);
        Assert.Equal("Объекты ассоциации: 3", field.Label);
        Assert.Collection(inspector.FieldPreview,
            row => Assert.Equal("Объекты ассоциации: 3", row.Text),
            row => Assert.Equal("1. 1.0.1.8.0.0 · Register · класс 3 · версия 0", row.Text),
            row => Assert.Equal("2. Запись без корректного OBIS, класса или версии", row.Text),
            row => Assert.Equal("3. 1.0.1.8.0.2 · Register · класс 3 · версия 0", row.Text));
        Assert.Equal(segmented ? 2 : 1, field.Field.Ranges.Count);
        var bytes = inspector.SelectedPacket.Packet.Bytes;
        Assert.Equal(encoded, field.Field.Ranges.SelectMany(range => bytes.Skip(range.Offset).Take(range.Length)).ToArray());
        Assert.Contains(inspector.Fields.SelectMany(item => item.Flatten()), item => item.Field.Name == "Полученное значение");
    }

    [Fact]
    public async Task SelectedPacket_LargeAssociationBlockAssembly_ShowsAllObjectsBeyondFieldLimit()
    {
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace()) { SourceIndex = 1 };
        const int objectCount = 1100;
        var objects = DlmsValue.Array(Enumerable.Range(0, objectCount).Select(index => AssociationObject(index)).ToArray());
        var chunks = new AxdrCodec().EncodeBytes(objects).Chunk(512).ToArray();
        var codec = new ApduCodec();
        var lines = new List<string> { $"TX: {FormatHex(CreateWrapperFrame(AssociationObjectListGet))}" };
        for (int index = 0; index < chunks.Length; index++)
        {
            uint blockNumber = (uint)index + 1;
            bool last = index == chunks.Length - 1;
            var block = new GetBlockResponse(0xC1, last, blockNumber, [.. chunks[index]]);
            lines.Add($"RX: {FormatHex(CreateWrapperFrame(codec.EncodeBytes(block), rx: true))}");
            if (!last)
                lines.Add($"TX: {FormatHex(CreateWrapperFrame(codec.EncodeBytes(new GetNextRequest(0xC1, blockNumber))))}");
        }
        inspector.InputText = string.Join('\n', lines);
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);

        inspector.SelectedPacket = inspector.Packets[^1];

        Assert.True(inspector.SelectedPacket.IsAssembled);
        Assert.False(inspector.SelectedPacket.HasError);
        Assert.Contains("предел отображения полей", inspector.SelectedPacket.Packet.Diagnostic);
        Assert.Equal(chunks.Length, inspector.SelectedField?.Field.Ranges.Count);
        Assert.Equal(objectCount + 1, inspector.FieldPreview.Count);
        Assert.Equal("Объекты ассоциации: 1100", inspector.FieldPreview[0].Text);
        Assert.Equal("1100. 1.0.1.8.4.75 · Register · класс 3 · версия 0", inspector.FieldPreview[^1].Text);
    }

    [Fact]
    public async Task SelectedField_OctetString_ShowsValidEncodingsAndStaysSelectedDuringHover()
    {
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace()) { SourceIndex = 1 };
        inspector.InputText = "RX: C4 01 C1 00 09 03 41 42 43";
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);

        var fields = inspector.Fields.SelectMany(f => f.Flatten()).ToArray();
        var byteValue = fields.Single(f => f.Field.Name == "Значение");
        inspector.SelectedField = byteValue;
        var preview = inspector.FieldPreview;
        Assert.Equal(
            new[] { "Значение · OctetString (3 байт)", "HEX: 414243", "Windows-1251: ABC", "UTF-8: ABC", "ASCII: ABC" },
            preview.Select(row => row.Text));

        var length = fields.Single(f => f.Field.Name == "Длина");
        inspector.HoverField(length);
        Assert.Same(preview, inspector.FieldPreview);
        Assert.Contains(length.Field.Name, inspector.ByteHighlightText);

        inspector.SelectedField = length;
        Assert.Equal("Длина: 3", Assert.Single(inspector.FieldPreview).Text);
        inspector.SelectedPacket = null;
        Assert.Empty(inspector.FieldPreview);
    }

    [Fact]
    public async Task HoverField_ObisField_HighlightsAllSixBytes()
    {
        // Arrange
        using var inspector = await CreateInspectorAsync();
        var vmObis = inspector.Fields.SelectMany(f => f.Flatten()).Single(f => f.Field.Name == "OBIS / logical name");

        // Act
        inspector.HoverField(vmObis);

        // Assert
        Assert.Equal(6, inspector.ByteRows.SelectMany(r => r.Bytes).Count(b => b.IsHighlighted));
    }

    [Fact]
    public async Task HoverByte_ClassIdByte_HighlightsClassIdField()
    {
        // Arrange
        using var inspector = await CreateInspectorAsync();
        var classByte = inspector.ByteRows.SelectMany(r => r.Bytes).Single(b => b.Offset == 4);

        // Act
        inspector.HoverByte(classByte);

        // Assert
        Assert.Equal("Class ID", inspector.ActiveField?.Field.Name);
        Assert.NotNull(inspector.ActiveField);
        Assert.True(inspector.ActiveField.IsHighlighted, "byte hover did not highlight field/value");
    }

    [Fact]
    public async Task SelectByte_ClassIdByte_PinsFieldAfterPointerLeaves()
    {
        // Arrange
        using var inspector = await CreateInspectorAsync();
        var classByte = inspector.ByteRows.SelectMany(r => r.Bytes).Single(b => b.Offset == 4);
        inspector.HoverByte(classByte);

        // Act
        inspector.SelectByte(classByte);
        inspector.HoverByte(null);

        // Assert
        Assert.Equal("Class ID", inspector.SelectedField?.Field.Name);
        Assert.Equal("3", inspector.FieldValue);
    }

    [Fact]
    public async Task SourceIndex_ReturnToPastedLog_PreservesLogAndSelection()
    {
        // Arrange
        using var inspector = await CreateInspectorAsync();
        var classByte = inspector.ByteRows.SelectMany(r => r.Bytes).Single(b => b.Offset == 4);
        inspector.SelectByte(classByte);

        // Act
        inspector.SourceIndex = 0;
        inspector.SourceIndex = 1;

        // Assert
        Assert.Contains("TX:", inspector.InputText);
        Assert.Equal("Class ID", inspector.SelectedField?.Field.Name);
    }

    [Fact]
    public async Task SelectedPacket_CorrelatedResponse_ShowsRequestObisWithoutByteRange()
    {
        // Arrange
        using var inspector = await CreateInspectorAsync();

        // Act
        inspector.SelectedPacket = inspector.Packets[1];

        // Assert
        var responseFields = inspector.Fields.SelectMany(f => f.Flatten()).ToArray();
        Assert.True(responseFields.Any(f => f.Field.Name == "OBIS из запроса" && f.Field.Value.Contains("1.0.32.7.0.255") && f.Field.Ranges.Count == 0),
            "Response structure lost correlated OBIS or invented byte offsets for it");
    }

    [Fact]
    public async Task SelectedPacket_ScaledResponse_ShowsInterpretedValueAtEncodedRange()
    {
        // Arrange
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace());
        inspector.SourceIndex = 1;
        byte[] scalerRequest = GetRequestApdu.ToArray();
        scalerRequest[11] = 3;
        inspector.InputText = $"TX: {FormatHex(scalerRequest)}\nRX: C4 01 C1 00 02 02 0F FF 16 23\nTX: {FormatHex(GetRequestApdu)}\nRX: {FormatHex(GetResponseApdu)}";
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);

        // Act
        inspector.SelectedPacket = inspector.Packets[^1];

        // Assert
        var scaledFields = inspector.Fields.SelectMany(f => f.Flatten()).ToArray();
        var interpreted = scaledFields.Single(f => f.Field.Name == "Значение с scaler/unit");
        Assert.StartsWith("230.1 В", interpreted.Field.Value);
        Assert.Equal(scaledFields.Single(f => f.Field.Name == "Полученное значение").Field.Ranges, interpreted.Field.Ranges);
    }

    [Fact]
    public async Task AnalyzeTextCommand_CorruptHdlcFrame_HighlightsFcsIndependentlyOfActiveField()
    {
        // Arrange
        using var inspector = new PacketInspectorViewModel(new DiagnosticTrace());
        inspector.SourceIndex = 1;
        byte[] txFrame = CreateHdlcFrame([0xE6, 0xE6, 0, .. GetRequestApdu]);
        txFrame[^3] ^= 1;
        inspector.InputText = "RX: " + FormatHex(txFrame);

        // Act
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);

        // Assert
        Assert.True(inspector.Fields.Any(f => f.Field.Name == "Диагностика" && f.Field.Value.Contains("HDLC")), "packet diagnostics missing from structure");
        var fields = inspector.Fields.SelectMany(field => field.Flatten()).ToArray();
        var checksum = Assert.Single(fields, field => field.Field.Name == "FCS");
        var control = Assert.Single(fields, field => field.Field.Name == "Control");
        var bytes = inspector.ByteRows.SelectMany(row => row.Bytes).ToArray();
        Assert.Equal(new[] { txFrame.Length - 3, txFrame.Length - 2 }, bytes.Where(value => value.IsError).Select(value => value.Offset));

        inspector.SelectedField = control;
        Assert.True(checksum.IsError);
        Assert.False(checksum.IsHighlighted);
        Assert.All(bytes.Where(value => value.IsError), value => Assert.False(value.IsHighlighted));
        Assert.Same(control, Assert.Single(bytes, value => value.IsHighlighted).Owner);

        inspector.HoverField(checksum);
        Assert.True(checksum.IsHighlighted);
        Assert.Equal(bytes.Where(value => value.IsError), bytes.Where(value => value.IsHighlighted));

        inspector.HoverField(null);
        Assert.False(checksum.IsHighlighted);
        Assert.All(bytes.Where(value => value.IsError), value => Assert.False(value.IsHighlighted));
    }

    private static async Task<PacketInspectorViewModel> CreateInspectorAsync()
    {
        var inspector = new PacketInspectorViewModel(new DiagnosticTrace());
        inspector.SourceIndex = 1;
        inspector.InputText = $"TX: {FormatHex(GetRequestApdu)}\nRX: {FormatHex(GetResponseApdu)}";
        await inspector.AnalyzeTextCommand.ExecuteAsync(null);
        return inspector;
    }

    private static DlmsValue AssociationObject(int index, DlmsValue? rights = null) => DlmsValue.Structure(
        DlmsValue.Number(DlmsType.UInt16, 3), DlmsValue.Number(DlmsType.UInt8, 0),
        DlmsValue.Octets([1, 0, 1, 8, (byte)(index >> 8), (byte)index]),
        rights ?? DlmsValue.Structure(
            DlmsValue.Array(DlmsValue.Structure(DlmsValue.Number(DlmsType.Int8, 2),
                DlmsValue.Number(DlmsType.Enum, 1), DlmsValue.Null)),
            DlmsValue.Array()));

    private static string FormatHex(byte[] bytes) => string.Join(' ', bytes.Select(b => b.ToString("X2")));
}
