using Avalonia;
using EMCLDesktop.Services;
using EMCLDesktop.Services.PacketInspection;

namespace EMCLDesktop.ViewModels;

// Both viewers use the same decoded tree and the same most-specific field for each byte.
internal sealed class PacketStructure
{
    private readonly InspectorFieldViewModel?[] owners;
    private readonly bool[] errors;
    private readonly byte[] bytes;

    public PacketStructure(InspectedPacket? packet)
    {
        bytes = packet?.Bytes ?? [];
        owners = new InspectorFieldViewModel?[bytes.Length];
        errors = new bool[bytes.Length];
        Roots = packet is null ? [] : BuildRoots(packet);
        Fields = Roots.SelectMany(field => field.Flatten()).ToArray();
        foreach (var field in Fields)
        {
            foreach (var range in field.Field.Ranges)
            {
                int end = Math.Min(bytes.Length, range.Offset + range.Length);
                for (int offset = Math.Max(0, range.Offset); offset < end; offset++)
                {
                    if (field.IsError) errors[offset] = true;
                    if (owners[offset] is not { } owner || !field.IsAssemblySource &&
                        (field.ByteCount <= owner.ByteCount || owner.Field.Name is "Данные блока" or "Information"))
                        owners[offset] = field;
                }
            }
        }
    }

    public IReadOnlyList<InspectorFieldViewModel> Roots { get; }
    public IReadOnlyList<InspectorFieldViewModel> Fields { get; }

    private static IReadOnlyList<InspectorFieldViewModel> BuildRoots(InspectedPacket packet)
    {
        var roots = new List<InspectorFieldViewModel>();
        InspectionField? assemblySources = null;
        foreach (var field in packet.Fields)
        {
            if (field.Name == InspectedPacket.AssemblySourcesFieldName) assemblySources = field;
            else roots.Add(new(field));
        }

        var wireFields = roots.SelectMany(f => f.Flatten()).ToArray();
        var context = new List<InspectionField>();
        if (packet.Target is { } target && !wireFields.Any(f => f.Field.Name == "OBIS / logical name"))
            context.Add(new("OBIS из запроса", target.Description, [], []));
        if (packet.DataValue is { } value && packet.ValueText != DlmsDisplay.Value(value))
        {
            var encodedValue = wireFields.FirstOrDefault(f => f.Field.Name is "Полученное значение" or "Собранное значение");
            context.Add(new("Значение с scaler/unit", packet.ValueText, encodedValue?.Field.Ranges ?? [], []));
        }
        if (context.Count > 0) roots.Add(new(new("Контекст обмена", "", [], context)) { IsExpanded = true });
        if (!string.IsNullOrEmpty(packet.Diagnostic)) roots.Add(new(new("Диагностика", packet.Diagnostic, [], [])));
        if (assemblySources is not null) roots.Add(new(assemblySources) { IsExpanded = false });
        return roots;
    }

    public InspectorByteViewModel ByteAt(int offset) => new(offset, bytes[offset], owners[offset], errors[offset]);

    public static void Highlight(IReadOnlyList<InspectorByteViewModel> row, InspectionField? selected)
    {
        for (int i = 0; i < row.Count; i++)
        {
            var value = row[i];
            value.IsHighlighted = selected?.Contains(value.Offset) == true;
            bool previous = i > 0 && selected?.Contains(row[i - 1].Offset) == true;
            bool next = i + 1 < row.Count && selected?.Contains(row[i + 1].Offset) == true;
            value.ByteBorderThickness = value.IsHighlighted ? RangeBorder(previous, next) : new Thickness(1);
        }
    }

    internal static Thickness RangeBorder(bool previous, bool next) =>
        new(previous ? 0 : 1, 1, next ? 0 : 1, 1);
}
