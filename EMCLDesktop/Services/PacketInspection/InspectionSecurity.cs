using System.Collections.Immutable;
using EMCL.Protocol.Security;

namespace EMCLDesktop.Services.PacketInspection;

/// <summary>Keys for passive analysis; each packet is checked independently of session counters.</summary>
public sealed class InspectionSecurity
{
    private readonly ImmutableArray<byte> authentication, global, dedicated, client, server;

    public InspectionSecurity(string authenticationKey, string globalKey, string dedicatedKey, string clientTitle, string serverTitle)
    {
        authentication = Parse(authenticationKey, 16, "Ключ аутентификации");
        global = Parse(globalKey, 16, "Ключ шифрования");
        dedicated = string.IsNullOrWhiteSpace(dedicatedKey) ? [] : Parse(dedicatedKey, 16, "Выделенный ключ");
        client = Parse(clientTitle, 8, "System Title клиента");
        server = Parse(serverTitle, 8, "System Title прибора");
    }

    public byte[] Unprotect(byte[] apdu, string direction)
    {
        var sender = direction switch { "TX" => client, "RX" => server, _ => throw new InvalidOperationException("Неизвестно направление пакета: укажите TX или RX в логе.") };
        var protocol = new DlmsSecurityProtocol(new DlmsSecurityOptions
        {
            Suite = DlmsSecuritySuite.AesGcm128, AuthenticationKey = authentication, GlobalKey = global,
            DedicatedKey = dedicated, LocalSystemTitle = direction == "TX" ? server : client,
            PeerSystemTitle = sender, Counters = new MemoryInvocationCounterStore(),
            MinimumIncomingMode = ApduProtectionMode.None
        });
        return protocol.Unprotect(apdu, true);
    }

    private static ImmutableArray<byte> Parse(string value, int size, string name)
    {
        try
        {
            byte[] bytes = Convert.FromHexString(value.Trim());
            if (bytes.Length == size) return bytes.ToImmutableArray();
        }
        catch (FormatException) { }
        throw new ArgumentException($"{name}: укажите {size} байт в HEX без разделителей.");
    }
}
