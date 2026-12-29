using EMCL.Core.Codecs;
using EMCL.Core.Values;
using EMCL.Protocol.Axdr;

namespace EMCLDesktop.Services.PacketInspection;

public sealed record FieldDifference(string Name, string? Left, string? Right, bool Changed)
{
    internal InspectionField? LeftField { get; init; }
    internal InspectionField? RightField { get; init; }
    public string Description { get; init; } = "";
    public bool HasDescription => Description.Length != 0;
    public string LeftOffset => Offset(LeftField);
    public string RightOffset => Offset(RightField);

    private static string Offset(InspectionField? field) =>
        field?.Ranges.FirstOrDefault() is { Length: > 0 } range ? $"{range.Offset:X6}" : "";
}
internal readonly record struct ByteDifference(byte? Left, byte? Right)
{
    internal bool Changed => Left != Right;
}

internal static class PacketDifferences
{
    // Keep summary computation independent of UI formatting and field expansion.
    internal static bool FieldsMatch(InspectedPacket left, InspectedPacket right) =>
        left.ResultCode == right.ResultCode && left.ReturnDataError == right.ReturnDataError &&
        left.Selection?.Selector == right.Selection?.Selector &&
        EqualValue(left.Selection?.Parameters, right.Selection?.Parameters) &&
        EqualValue(left.DataValue, right.DataValue) &&
        (!PacketFieldDetails.HasProtocolFields(left) || !PacketFieldDetails.ProtocolFields(left, right).Any(field => field.Changed));

    internal static bool EqualValue(DlmsValue? left, DlmsValue? right)
    {
        if (left == right) return true;
        if (left is null || right is null || left.Type != right.Type) return false;
        // A-XDR retains the wire type and the contents of immutable byte and bit strings.
        // Comparing formatted text alone loses trailing bytes and precision.
        var codec = new AxdrCodec();
        return codec.EncodeBytes(left).AsSpan().SequenceEqual(codec.EncodeBytes(right));
    }

    internal static IEnumerable<FieldDifference> Fields(PacketPair pair)
    {
        var left = pair.Left?.Packet;
        var right = pair.Right?.Packet;
        if (left?.Target is not null || right?.Target is not null)
            yield return Field("Объект", left?.Target?.Description, right?.Target?.Description) with
            { Description = "OBIS определяет объект. Класс задаёт его структуру, номер указывает атрибут или метод." };
        if (left?.ResultCode is not null || right?.ResultCode is not null)
            yield return Field("Результат", left?.ResultCode?.ToString(), right?.ResultCode?.ToString()) with
            { Description = "Код выполнения операции. Success означает успешное выполнение." };
        if (left?.ReturnDataError is not null || right?.ReturnDataError is not null)
            yield return Field("Ошибка возвращаемых данных", left?.ReturnDataError?.ToString(), right?.ReturnDataError?.ToString()) with
            { Description = "Код ошибки при получении данных, возвращённых методом." };
        if (left?.Selection is not null || right?.Selection is not null)
        {
            yield return Field("Селектор", left?.Selection?.Selector.ToString(), right?.Selection?.Selector.ToString()) with
            { Description = "Способ выбора части данных атрибута, например по диапазону или номеру записи." };
            foreach (var field in Values("Параметры", left?.Selection?.Parameters, right?.Selection?.Parameters))
                yield return field;
        }
        if (left?.DataValue is not null || right?.DataValue is not null)
            foreach (var field in Values("Значение", left?.DataValue, right?.DataValue))
                yield return field;
        foreach (var field in PacketFieldDetails.ProtocolFields(left, right)) yield return field;
        if ((!pair.CanCompareFields || left?.Kind == "HDLC UA" || right?.Kind == "HDLC UA") &&
            (left?.Diagnostic.Length > 0 || right?.Diagnostic.Length > 0))
            yield return Field("Диагностика", left?.Diagnostic, right?.Diagnostic);
    }

    private static FieldDifference Field(string name, string? left, string? right) => new(name, left, right, left != right);

    private static IEnumerable<FieldDifference> Values(string name, DlmsValue? left, DlmsValue? right)
    {
        var a = left is null ? default : DlmsDisplay.CollectionItems(left);
        var b = right is null ? default : DlmsDisplay.CollectionItems(right);
        if (a.IsDefault || b.IsDefault || left!.Type != right!.Type)
        {
            yield return new(name, Format(left), Format(right), !EqualValue(left, right))
            {
                Description = name == "Значение" ? "Тип DLMS и данные, переданные в запросе или ответе." : ""
            };
            yield break;
        }

        yield return Field(name, DlmsDisplay.CollectionTitle(left.Type, a.Length),
            DlmsDisplay.CollectionTitle(right.Type, b.Length));
        if (left.Value is DlmsCompactArray first && right.Value is DlmsCompactArray second)
        {
            var codec = new AxdrCodec();
            string Description(DlmsCompactArray value) => Convert.ToHexString(codec.EncodeBytes(
                new DlmsValue(DlmsType.CompactArray, value with { Rows = [] })));
            yield return Field("Тип элементов", Description(first), Description(second));
        }

        for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            foreach (var field in Values($"{name}[{i}]", i < a.Length ? a[i] : null, i < b.Length ? b[i] : null))
                yield return field;
        }
    }

    private static string? Format(DlmsValue? value)
    {
        if (value is null) return null;
        if (value.Value is DlmsBitString bits)
            return $"{value.Type} · {bits.BitCount} бит · {Convert.ToHexString(bits.Bytes.AsSpan())}";
        if (value.Value is System.Collections.Immutable.ImmutableArray<byte> bytes)
            return $"{value.Type} · {Convert.ToHexString(bytes.AsSpan())}";
        return $"{value.Type} · {DlmsDisplay.Value(value)}";
    }

    internal static IEnumerable<ByteDifference> Bytes(PacketPair pair)
    {
        var left = pair.Left?.Bytes ?? [];
        var right = pair.Right?.Bytes ?? [];
        int a = 0, b = 0;
        while (a < left.Length && b < right.Length)
        {
            if (left[a] != right[b] && left.Length - a != right.Length - b)
            {
                // Equal-length frames compare at fixed offsets. For an insertion,
                // look for a short matching run in the longer frame to realign the tail.
                if (left.Length - a > right.Length - b)
                {
                    int skipLeft = FindShift(left, a, right, b);
                    for (int i = 0; i < skipLeft; i++) yield return new(left[a++], null);
                }
                else
                {
                    int skipRight = FindShift(right, b, left, a);
                    for (int i = 0; i < skipRight; i++) yield return new(null, right[b++]);
                }
            }
            yield return new(left[a++], right[b++]);
        }
        while (a < left.Length) yield return new(left[a++], null);
        while (b < right.Length) yield return new(null, right[b++]);
    }

    private static int FindShift(byte[] source, int start, byte[] other, int offset)
    {
        int length = Math.Min(4, other.Length - offset);
        int extra = source.Length - start - (other.Length - offset);
        int limit = Math.Min(64, extra);
        for (int shift = 1; shift <= limit; shift++)
        {
            if (source[start + shift] != other[offset]) continue;
            if (source.AsSpan(start + shift, length).SequenceEqual(other.AsSpan(offset, length))) return shift;
        }
        if (extra > limit && source.AsSpan(start + extra, length).SequenceEqual(other.AsSpan(offset, length))) return extra;
        return 0;
    }
}
