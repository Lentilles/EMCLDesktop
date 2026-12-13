using System.Collections.Immutable;
using EMCL.Protocol.Security;
using EMCLDesktop.Services.PacketInspection;
using Xunit;
using static EMCLDesktop.Tests.PacketTestData;

namespace EMCLDesktop.Tests;

public sealed class PacketDecryptionTests
{
    private const string Auth = "000102030405060708090A0B0C0D0E0F";
    private const string Key = "101112131415161718191A1B1C1D1E1F";
    private const string Client = "4142434445464748";
    private const string Server = "494A4B4C4D4E4F50";
    private static ImmutableArray<byte> Hex(string value) => Convert.FromHexString(value).ToImmutableArray();
    private static DlmsSecurityProtocol Protocol(bool client) => new(new DlmsSecurityOptions
    {
        Suite = DlmsSecuritySuite.AesGcm128, AuthenticationKey = Hex(Auth), GlobalKey = Hex(Key),
        LocalSystemTitle = Hex(client ? Client : Server), PeerSystemTitle = Hex(client ? Server : Client),
        Counters = new MemoryInvocationCounterStore()
    });

    [Fact]
    public void ProtectedExchange_DecodesAndCorrelatesWithoutMappingCleartextToCiphertext()
    {
        var analyzer = new PacketAnalyzer(security: new InspectionSecurity(Auth, Key, "", Client, Server));
        byte[] request = Protocol(true).Protect(GetRequestApdu, true);
        byte[] response = Protocol(false).Protect(GetResponseApdu, true);
        analyzer.Feed(new(request, "TX", ExplicitApdu: true));
        analyzer.Feed(new(response, "RX", ExplicitApdu: true));
        var packets = analyzer.Snapshot();
        Assert.Equal(2, packets.Count);
        Assert.Equal("1.0.32.7.0.255", packets[1].Target?.Obis);
        Assert.Equal(2301, packets[1].DataValue?.AsInt64());
        Assert.Contains(packets[0].Fields, f => f.Name == "Расшифрованный APDU");
        Assert.Empty(packets[0].Fields.Last().Ranges);
    }

    [Fact]
    public void TextLog_DecryptsProtectedApdus()
    {
        var security = new InspectionSecurity(Auth, Key, "", Client, Server);
        var text = $"TX APDU: {Convert.ToHexString(Protocol(true).Protect(GetRequestApdu, true))}\n" +
                   $"RX APDU: {Convert.ToHexString(Protocol(false).Protect(GetResponseApdu, true))}";
        var packets = PacketAnalyzer.AnalyzeText(text, out _, out _, security: security);
        Assert.Equal(2, packets.Count);
        Assert.Equal("1.0.32.7.0.255", packets[1].Target?.Obis);
    }

    [Fact]
    public void WrongKey_ReportsFailureWithoutExposingPlaintext()
    {
        var analyzer = new PacketAnalyzer(security: new InspectionSecurity(Auth, Auth, "", Client, Server));
        analyzer.Feed(new(Protocol(true).Protect(GetRequestApdu, true), "TX", ExplicitApdu: true));
        var packet = Assert.Single(analyzer.Snapshot());
        Assert.True(packet.HasError);
        Assert.Contains("Не удалось расшифровать", packet.Diagnostic);
        Assert.DoesNotContain(packet.Fields, f => f.Name == "Расшифрованный APDU");
    }
}
