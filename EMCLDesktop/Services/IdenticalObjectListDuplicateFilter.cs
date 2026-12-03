using EMCL.Core.Codecs;
using EMCL.Core.Objects;
using EMCL.Core.Values;
using EMCL.Objects.Association;
using EMCL.Protocol.Axdr;

namespace EMCLDesktop.Services;

// Mirrors the duplicate handling used by EMCL.Examples for meters that repeat
// byte-identical object_list entries.
internal sealed class IdenticalObjectListDuplicateFilter(ProtocolLimits limits)
{
    private readonly AxdrCodec codec = new(limits);
    private readonly Dictionary<LogicalName, DlmsValue> firstByName = new();

    public bool IsDuplicate(AssociationObjectEntry entry)
    {
        if (firstByName.TryAdd(entry.LogicalName, entry.RawValue))
            return false;

        var first = firstByName[entry.LogicalName];
        return codec.EncodeBytes(first).AsSpan().SequenceEqual(codec.EncodeBytes(entry.RawValue));
    }
}
