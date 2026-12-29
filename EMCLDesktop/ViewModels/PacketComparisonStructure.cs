using EMCLDesktop.Services.PacketInspection;

namespace EMCLDesktop.ViewModels;

internal sealed class PacketComparisonStructure
{
    private readonly Dictionary<InspectionField, FieldDifference> owners = new(ReferenceEqualityComparer.Instance);
    public PacketStructure Left { get; }
    public PacketStructure Right { get; }
    public IReadOnlyList<FieldDifference> Fields { get; }

    public PacketComparisonStructure(PacketPair pair)
    {
        Left = new(pair.Left?.ForInspection());
        Right = new(pair.Right?.ForInspection());
        Fields = CompareFields(pair).ToArray();
        foreach (var row in Fields)
        {
            if (row.LeftField is { } a) owners[a] = row;
            if (row.RightField is { } b) owners[b] = row;
        }
    }

    public FieldDifference? OwnerOf(InspectorByteViewModel? value) =>
        value?.Owner is { } field ? owners.GetValueOrDefault(field.Field) : null;

    private IEnumerable<FieldDifference> CompareFields(PacketPair pair)
    {
        var details = PacketDifferences.Fields(pair).ToLookup(field => field.Name);
        var used = new HashSet<string>();
        var first = Ordered(Left);
        var second = Ordered(Right);
        var leftKeys = first.Select(item => item.Key).ToHashSet();
        var rightByKey = second.ToDictionary(item => item.Key, item => item.Field);
        int next = 0;
        foreach (var (key, field) in first)
        {
            if (rightByKey.TryGetValue(key, out var other))
            {
                while (next < second.Count && second[next].Key != key)
                {
                    if (!leftKeys.Contains(second[next].Key)) yield return Row(null, second[next].Field);
                    next++;
                }
                if (next < second.Count) next++;
            }
            yield return Row(field, other);
        }
        for (; next < second.Count; next++)
            if (!leftKeys.Contains(second[next].Key)) yield return Row(null, second[next].Field);

        // Negotiated limits and information inferred from another packet have no wire offsets.
        foreach (var detail in details.SelectMany(group => group))
            if (!used.Contains(detail.Name) && (detail.Name is "Объект" or "Результат" or "Диагностика" or
                "Ошибка возвращаемых данных" || detail.Name.StartsWith("Итог ", StringComparison.Ordinal)))
                yield return detail;

        FieldDifference Row(InspectionField? a, InspectionField? b)
        {
            string name = (a ?? b)!.Name;
            string key = name switch
            {
                "Результат операции" => "Результат",
                "Ошибка return data" => "Ошибка возвращаемых данных",
                "Access selector" => "Селектор",
                "OBIS из запроса" => "Объект",
                "Полученное значение" or "Переданное значение" or "Собранное значение" => "Значение",
                _ => name
            };
            var detail = details[key].FirstOrDefault();
            if (detail is not null) used.Add(key);
            string? x = a?.Value;
            string? y = b?.Value;
            bool changed = detail?.Changed ?? (x != y || a is null || b is null);
            return new(name, x, y, changed)
            {
                LeftField = a, RightField = b,
                Description = detail?.Description ?? ""
            };
        }
    }

    private static List<((string Name, int Index) Key, InspectionField Field)> Ordered(PacketStructure structure)
    {
        var occurrences = new Dictionary<string, int>();
        var ordered = new List<((string Name, int Index), InspectionField)>();
        foreach (var node in structure.Fields.OrderBy(node => node.Field.Ranges.Count > 0
                     ? node.Field.Ranges[0].Offset : int.MaxValue))
        {
            var field = node.Field;
            if (field.Name == "Контекст обмена") continue;
            string key = field.Name == "Собранное значение" ? "Полученное значение" : field.Name;
            int index = occurrences.GetValueOrDefault(key);
            occurrences[key] = index + 1;
            ordered.Add(((key, index), field));
        }
        return ordered;
    }
}
