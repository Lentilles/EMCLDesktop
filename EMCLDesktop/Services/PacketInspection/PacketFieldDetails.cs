using System.Globalization;
using EMCL.Protocol.Apdu;

namespace EMCLDesktop.Services.PacketInspection;

internal static class PacketFieldDetails
{
    internal static bool HasProtocolFields(InspectedPacket packet) => packet.Kind is
        "HDLC SNRM" or "HDLC UA" or "HDLC DISC" or "HDLC DM" or "HDLC FRMR" or
        "AARQ" or "AARE" or "Initiate request" or "Initiate response" or "RLRQ" or "RLRE";

    internal static IEnumerable<FieldDifference> ProtocolFields(InspectedPacket? left, InspectedPacket? right)
    {
        var kind = (left ?? right)?.Kind;
        if (kind is "HDLC SNRM" or "HDLC UA")
        {
            foreach (var field in LinkParameters(left, right, kind == "HDLC UA")) yield return field;
        }
        else if (kind is "AARQ" or "AARE" or "Initiate request" or "Initiate response" or "RLRQ" or "RLRE")
        {
            var a = AssociationFields(left).ToDictionary(field => field.Name);
            var b = AssociationFields(right).ToDictionary(field => field.Name);
            foreach (var name in a.Keys.Union(b.Keys))
            {
                var first = a.GetValueOrDefault(name);
                var second = b.GetValueOrDefault(name);
                yield return new(name, first.Value, second.Value, first.Value != second.Value)
                {
                    Description = first.Description ?? second.Description
                };
            }
        }
        if (left?.Target is not null || right?.Target is not null || kind is "GET response" or "SET response" or "ACTION response")
            foreach (var field in OperationFields(left, right)) yield return field;
        foreach (var field in HeaderFields(left, right)) yield return field;
    }

    private static IEnumerable<FieldDifference> OperationFields(InspectedPacket? left, InspectedPacket? right)
    {
        var a = left?.Fields.FirstOrDefault(field => field.Name == "DLMS");
        var b = right?.Fields.FirstOrDefault(field => field.Name == "DLMS");
        if (a is null && b is null) yield break;
        var fields = (a?.Children ?? []).Concat(b?.Children ?? []).DistinctBy(field => field.Name);
        foreach (var field in fields)
        {
            string description = field.Name switch
            {
                "APDU tag" => "Тип сообщения DLMS, например запрос чтения GET или ответ на него.",
                "Вариант" => "Форма сообщения. Normal передаёт данные целиком, block / next — по блокам.",
                "Invoke ID / priority" => "Идентификатор связывает запрос с ответом. Биты класса и приоритета задают подтверждение и срочность.",
                "Class ID" => "Класс COSEM задаёт набор атрибутов и методов объекта.",
                "OBIS / logical name" => "Логическое имя объекта из шести групп OBIS.",
                "Attribute ID" => "Номер атрибута объекта, который читают или записывают.",
                "Method ID" => "Номер вызываемого метода объекта.",
                "Selective access присутствует" => "Указывает, запрошена ли только часть данных атрибута.",
                "Параметры присутствуют" => "Указывает, переданы ли аргументы метода.",
                "Result choice" => "Ответ содержит данные или код ошибки доступа.",
                "Return parameters присутствуют" => "Указывает, вернул ли метод дополнительные данные.",
                "Return choice" => "Метод вернул значение или ошибку доступа к данным.",
                "Block number" => "Порядковый номер блока в передаче.",
                "Last block" => "Признак последнего блока передачи.",
                _ => ""
            };
            if (description.Length == 0) continue;
            var x = a?.Children.FirstOrDefault(item => item.Name == field.Name)?.Value;
            var y = b?.Children.FirstOrDefault(item => item.Name == field.Name)?.Value;
            // These are wire details. The semantic comparison also accepts assembled block responses.
            yield return new(field.Name, x, y, false) { Description = description };
        }
    }

    private static IEnumerable<FieldDifference> LinkParameters(InspectedPacket? left, InspectedPacket? right, bool response)
    {
        var a = left?.Fields.FirstOrDefault(field => field.Name == InspectionField.HdlcParametersName);
        var b = right?.Fields.FirstOrDefault(field => field.Name == InspectionField.HdlcParametersName);
        string sender = response ? "Счётчик" : "Клиент";
        string receiver = response ? "клиента" : "счётчика";
        string role = response ? "Ответ счётчика" : "Предложение клиента";
        yield return Parameter("maxTx", $"{sender} передаёт до этого числа байт в поле Information одного кадра.");
        yield return Parameter("maxRx", $"{sender} принимает до этого числа байт в поле Information одного кадра.");
        yield return Parameter("windowTx", $"{sender} может отправить столько кадров до подтверждения от {receiver}.");
        yield return Parameter("windowRx", $"{sender} может принять столько кадров до отправки подтверждения.");

        var first = left?.NegotiatedLink;
        var second = right?.NegotiatedLink;
        if (first is not null || second is not null)
        {
            yield return Effective("Итог MAX TX", first?.MaximumTransmitInformationBytes, second?.MaximumTransmitInformationBytes,
                "Клиент → счётчик. Меньшее из maxTx клиента и maxRx счётчика, в байтах.");
            yield return Effective("Итог MAX RX", first?.MaximumReceiveInformationBytes, second?.MaximumReceiveInformationBytes,
                "Счётчик → клиент. Меньшее из maxRx клиента и maxTx счётчика, в байтах.");
            yield return Effective("Итог окна TX", first?.TransmitWindowFrames, second?.TransmitWindowFrames,
                "Сколько кадров клиент может отправить без подтверждения счётчика.");
            yield return Effective("Итог окна RX", first?.ReceiveWindowFrames, second?.ReceiveWindowFrames,
                "Сколько кадров клиент может принять до подтверждения счётчику.");
        }

        FieldDifference Parameter(string name, string description)
        {
            var x = a?.Children.FirstOrDefault(item => item.Name == name)?.Value;
            var y = b?.Children.FirstOrDefault(item => item.Name == name)?.Value;
            string defaultValue = name.StartsWith("max", StringComparison.Ordinal) ? "128 байт" : "1 кадр";
            string fallback = x is null or "0" || y is null or "0" ? $" По умолчанию — {defaultValue}." : "";
            return new(name, x, y, x != y) { Description = $"{role}. {description}{fallback}" };
        }

        static FieldDifference Effective(string name, int? x, int? y, string description) =>
            new(name, x?.ToString(CultureInfo.InvariantCulture), y?.ToString(CultureInfo.InvariantCulture), x != y)
            { Description = description };
    }

    private static IEnumerable<FieldDifference> HeaderFields(InspectedPacket? left, InspectedPacket? right)
    {
        var a = left?.Fields.FirstOrDefault(field => field.Name is "HDLC" or "Wrapper");
        var b = right?.Fields.FirstOrDefault(field => field.Name is "HDLC" or "Wrapper");
        if (a is null && b is null) yield break;
        foreach (var name in (a?.Children ?? []).Select(f => f.Name).Union((b?.Children ?? []).Select(f => f.Name)))
        {
            var x = a?.Children.FirstOrDefault(f => f.Name == name)?.Value;
            var y = b?.Children.FirstOrDefault(f => f.Name == name)?.Value;
            string description = name switch
            {
                "Destination" or "Destination wPort" => "Адрес получателя кадра.",
                "Source" or "Source wPort" => "Адрес отправителя кадра.",
                "Control" when (left ?? right)?.Kind == "HDLC SNRM" => "Клиент запрашивает установку канала HDLC и предлагает параметры обмена.",
                "Control" when (left ?? right)?.Kind == "HDLC UA" => "Счётчик подтверждает запрос установки или закрытия канала HDLC.",
                "Control" => "Тип кадра и управляющие биты. N(S) — номер отправленного кадра, N(R) — номер ожидаемого.",
                "Frame format" => "Длина кадра и признак продолжения данных в следующем кадре.",
                "HCS" => "Контрольная сумма заголовка HDLC.",
                "FCS" => "Контрольная сумма всего кадра HDLC.",
                "Information" => "Размер информационного поля в байтах, включая LLC при его наличии.",
                "Payload length" => "Размер данных DLMS в байтах без заголовка Wrapper.",
                "Version" => "Версия протокола Wrapper.",
                _ => "Ограничитель кадра HDLC."
            };
            // Sequence numbers and frame sizes are informational in the DLMS comparison.
            bool compare = (left ?? right) is { } packet && HasProtocolFields(packet) &&
                name is "Source" or "Destination" or "Source wPort" or "Destination wPort" or "HCS" or "FCS";
            yield return new(name, x, y, compare && x != y) { Description = description };
        }
    }

    private static IEnumerable<(string Name, string Value, string Description)> AssociationFields(InspectedPacket? packet)
    {
        if (packet is null) yield break;
        var seen = new HashSet<string>();
        foreach (var field in Descendants(packet.Fields))
        {
            string description = field.Name switch
            {
                "DLMS version" => "Версия прикладного протокола DLMS.",
                "Conformance" => "Набор служб DLMS. В запросе — предложенные, в ответе — согласованные.",
                "Max receive PDU size" => "Максимальный размер сообщения DLMS, которое принимает отправитель этого кадра, в байтах.",
                "VAA name" => "Способ адресации объектов. 0x0007 означает логические имена (LN).",
                "QoS" => "Запрошенный или согласованный класс обслуживания.",
                "Response allowed" => "Разрешён ли ответ на запрос инициализации.",
                "Authentication mechanism" => "Идентификатор механизма аутентификации.",
                "ACSE requirements" => "Функции управления ассоциацией, которые запрашивает сторона.",
                "Application context / diagnostic choice" => "Контекст ассоциации и способ адресации объектов.",
                "Association result / diagnostic choice" => "Результат установки ассоциации. 0 — принято, 1 — постоянный отказ, 2 — временный отказ.",
                "Result source diagnostic" => "Источник и причина отказа или требование дополнительной аутентификации.",
                _ => ""
            };
            if (description.Length == 0 || !seen.Add(field.Name)) continue;
            var value = field.Value;
            if (field.Name == "Conformance" && uint.TryParse(value.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits))
                value += $" · {(DlmsConformance)bits}";
            if (field.Name == "Max receive PDU size" && value == "0") value += " · без ограничения";
            if (value.Length == 0)
                value = string.Join(" · ", Descendants(field.Children).Where(item => item.Name == "Содержимое").Select(item => item.Value));
            yield return (field.Name, value, description);
        }
    }

    private static IEnumerable<InspectionField> Descendants(IReadOnlyList<InspectionField> fields)
    {
        foreach (var field in fields)
        {
            yield return field;
            foreach (var child in Descendants(field.Children)) yield return child;
        }
    }
}
