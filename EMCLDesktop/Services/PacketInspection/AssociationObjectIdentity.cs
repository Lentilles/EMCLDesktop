using EMCL.Core.Objects;
using EMCL.Core.Values;

namespace EMCLDesktop.Services.PacketInspection;

internal readonly record struct AssociationObjectIdentity(string Obis, ushort ClassId, byte Version)
{
    public string Description
    {
        get
        {
            string name = CatalogDefinitions.Find(ClassId, Version) is { } definition ? $"{definition.Name} · " : "";
            return $"{Obis} · {name}класс {ClassId} · версия {Version}";
        }
    }

    // An invalid access-rights structure must not hide a valid object identity.
    public static bool TryRead(DlmsValue entry, out AssociationObjectIdentity identity)
    {
        identity = default;
        if (entry.Type != DlmsType.Structure || entry.Items.Length < 3 ||
            entry.Items[0].Type != DlmsType.UInt16 || entry.Items[1].Type != DlmsType.UInt8 ||
            entry.Items[2] is not { Type: DlmsType.OctetString, Bytes.Length: LogicalName.EncodedLength } logicalName)
            return false;

        identity = new(LogicalName.FromBytes(logicalName.Bytes.AsSpan()).ToString(),
            (ushort)entry.Items[0].AsUInt64(), (byte)entry.Items[1].AsUInt64());
        return true;
    }
}
