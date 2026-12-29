using EMCL.Core.Values;

namespace EMCLDesktop.Services.PacketInspection;

public sealed class ObjectComparisonRow
{
    private readonly List<DlmsValue> leftEntries = [];
    private readonly List<DlmsValue> rightEntries = [];
    private readonly List<ComparisonPacket> leftPackets = [];
    private readonly List<ComparisonPacket> rightPackets = [];
    private readonly List<(PacketPair Pair, bool Changed)> exchanges = [];
    private bool different;

    internal ObjectComparisonRow(string obis, ushort classId)
    {
        Obis = obis;
        ClassId = classId;
    }

    public string Obis { get; }
    public ushort ClassId { get; }
    public string Left => Describe(leftEntries, leftPackets.Count);
    public string Right => Describe(rightEntries, rightPackets.Count);
    public bool Changed => different || leftEntries.Count != rightEntries.Count;
    public string Status => leftPackets.Count == 0 && leftEntries.Count == 0 ? "Только справа" :
        rightPackets.Count == 0 && rightEntries.Count == 0 ? "Только слева" :
        Changed ? "Различия" : "Совпадает";

    private string Describe(List<DlmsValue> entries, int count)
    {
        if (entries.Count == 0 && count == 0) return "—";
        string identity = entries.Count == 0 ? $"{Obis} · класс {ClassId}" :
            AssociationObjectIdentity.TryRead(entries[0], out var item) ? item.Description : Obis;
        return count == 0 ? identity : $"{identity} · пакетов: {count}";
    }

    internal void AddEntry(DlmsValue entry, bool left)
    {
        var entries = left ? leftEntries : rightEntries;
        var opposite = left ? rightEntries : leftEntries;
        if (entries.Count < opposite.Count)
            different |= !PacketDifferences.EqualValue(entry, opposite[entries.Count]);
        entries.Add(entry);
    }

    internal void AddPacket(ComparisonPacket packet, bool left) => (left ? leftPackets : rightPackets).Add(packet);

    internal void ComparePackets(CancellationToken token)
    {
        // The order of accesses to other objects is irrelevant in the object view.
        foreach (var pair in LogComparison.MatchPackets(leftPackets, rightPackets, token))
        {
            bool changed = !pair.CanCompareFields || !PacketDifferences.FieldsMatch(pair.Left!.Packet, pair.Right!.Packet);
            exchanges.Add((pair, changed));
            different |= changed;
        }
    }

    internal IEnumerable<FieldDifference> Details()
    {
        for (int i = 0; i < Math.Max(leftEntries.Count, rightEntries.Count); i++)
        {
            var left = i < leftEntries.Count ? leftEntries[i] : null;
            var right = i < rightEntries.Count ? rightEntries[i] : null;
            string? a = left?.Items[1].AsUInt64().ToString();
            string? b = right?.Items[1].AsUInt64().ToString();
            string label = leftEntries.Count > 1 || rightEntries.Count > 1 ? $" · запись {i + 1}" : "";
            yield return new("Версия" + label, a, b, a != b);
            var rightsA = left?.Items.Length > 3 ? left.Items[3] : null;
            var rightsB = right?.Items.Length > 3 ? right.Items[3] : null;
            yield return new("Права доступа" + label, rightsA is null ? null : DlmsDisplay.Value(rightsA),
                rightsB is null ? null : DlmsDisplay.Value(rightsB), !PacketDifferences.EqualValue(rightsA, rightsB));
        }

        foreach (var (pair, changed) in exchanges)
        {
            var packet = (pair.Left ?? pair.Right)!.Packet;
            var target = packet.Target!;
            string member = target.IsMethod ? $"Метод {target.Index}" : $"Атрибут {target.Index}";
            string operation = pair.Ambiguous ? "Неоднозначно" : packet.Kind;
            yield return new($"{member}\n{operation}", DescribePacket(pair.Left), DescribePacket(pair.Right), changed);
        }
    }

    private static string? DescribePacket(ComparisonPacket? source)
    {
        if (source is null) return null;
        var packet = source.Packet;
        string value = packet.DataValue is { } data ? $"{data.Type} · {packet.ValueText}" :
            packet.ResultCode?.ToString() ?? packet.Diagnostic;
        return $"№ {source.FirstFrameId} · {packet.Direction}" + (value.Length == 0 ? "" : $"\n{value}");
    }
}

internal sealed record ObjectComparison(IReadOnlyList<ObjectComparisonRow> Rows, int InvalidLeft, int InvalidRight)
{
    internal static ObjectComparison Create(LogComparison comparison, CancellationToken token)
    {
        var objects = new Dictionary<(string Obis, ushort ClassId), ObjectComparisonRow>();
        int invalidLeft = ReadPackets(comparison.LeftPackets, true);
        int invalidRight = ReadPackets(comparison.RightPackets, false);
        foreach (var row in objects.Values)
        {
            token.ThrowIfCancellationRequested();
            row.ComparePackets(token);
        }
        return new(objects.Values.ToArray(), invalidLeft, invalidRight);

        ObjectComparisonRow Get(string obis, ushort classId)
        {
            if (!objects.TryGetValue((obis, classId), out var row))
                objects.Add((obis, classId), row = new(obis, classId));
            return row;
        }

        int ReadPackets(IReadOnlyList<ComparisonPacket> packets, bool left)
        {
            int invalid = 0;
            foreach (var packet in packets)
            {
                token.ThrowIfCancellationRequested();
                if (packet.Packet.Target is not { } target) continue;
                var list = packet.Packet.Fields.FirstOrDefault(field => field.Name == InspectionField.AssociationObjectsName);
                if (list?.DecodedValue is not { } value)
                {
                    Get(target.Obis, target.ClassId).AddPacket(packet, left);
                    continue;
                }
                foreach (var entry in value.Items)
                {
                    token.ThrowIfCancellationRequested();
                    if (AssociationObjectIdentity.TryRead(entry, out var item))
                        Get(item.Obis, item.ClassId).AddEntry(entry, left);
                    else invalid++;
                }
            }
            return invalid;
        }
    }
}
