using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using EMCL.Core.Codecs;
using EMCL.Core.Objects;
using EMCL.Core.Operations;
using EMCL.Core.Values;
using EMCL.Framing;
using EMCL.Framing.Hdlc.Frames;
using EMCL.Objects.Definitions;
using EMCL.Protocol.Acse;
using EMCL.Protocol.Apdu;
using EMCL.Protocol.Axdr;

namespace EMCLDesktop.Services.PacketInspection;

/// <summary>Passive, incremental analysis. Never sends data or changes a meter session.</summary>
public sealed class PacketAnalyzer
{
    public const int MaxMessageBytes = 1024 * 1024;
    public const int MaxPackets = 50_000;
    private readonly Dictionary<long, InspectedPacket> packets = [];
    private readonly Queue<long> packetOrder = [];
    private readonly HashSet<long> changedPackets = [];
    private int packetLimit;
    private readonly InspectionSecurity? security;

    public PacketAnalyzer(int packetLimit = MaxPackets, InspectionSecurity? security = null)
    {
        this.security = security;
        SetPacketLimit(packetLimit);
    }

    public long TotalPackets => nextId;
    public long FirstPacketId => packetOrder.TryPeek(out long id) ? id : nextId + 1;

    public void SetPacketLimit(int limit)
    {
        if (limit < 1 || limit > MaxPackets) throw new ArgumentOutOfRangeException(nameof(limit));
        packetLimit = limit;
        TrimPackets();
    }

    public IReadOnlyList<InspectedPacket> TakeChanges()
    {
        var result = changedPackets.Order().Select(id => packets[id]).ToArray();
        changedPackets.Clear();
        return result;
    }

    private void TrimPackets()
    {
        while (packetOrder.Count > packetLimit)
        {
            long id = packetOrder.Dequeue();
            packets.Remove(id);
            changedPackets.Remove(id);
            foreach (var stream in streams.Values)
                if (stream.PendingId == id) stream.PendingId = 0;
        }
    }
    private readonly Dictionary<string, StreamBuffer> streams = [];
    private readonly Dictionary<string, PendingRequest> requests = [];
    private readonly Dictionary<string, SegmentTransfer> segments = [];
    private readonly Dictionary<string, BlockTransfer> blocks = [];
    private readonly Dictionary<string, (sbyte Scaler, byte Unit)> scalers = [];
    private readonly Dictionary<string, (long Id, string Source, HdlcLinkParameters? Proposal)> pendingSnrm = [];
    private long nextId;

    private sealed class StreamBuffer
    {
        public byte[] Bytes = [];
        public List<SourcePart> Sources = [];
        public long PendingId;
    }
    private sealed record SourcePart(int Offset, int Length, InspectionInput Input);
    private sealed record PendingRequest(long PacketId, InspectionTarget Target, string Signature, bool Ambiguous = false);
    private sealed class SegmentTransfer
    {
        public List<(InspectedPacket Packet, MappedPayload Payload)> Parts = [];
        public int ExpectedSequence, ByteCount;
    }
    private sealed class BlockTransfer
    {
        public List<(InspectedPacket Packet, MappedPayload Payload)> Parts = [];
        public uint Expected = 1;
        public int ByteCount;
    }

    public static IReadOnlyList<InspectedPacket> AnalyzeText(string text, out int ignoredLines,
        CancellationToken cancellationToken = default, int packetLimit = MaxPackets) =>
        AnalyzeText(text, out ignoredLines, out _, cancellationToken, packetLimit);

    public static IReadOnlyList<InspectedPacket> AnalyzeText(string text, out int ignoredLines, out long totalPackets,
        CancellationToken cancellationToken = default, int packetLimit = MaxPackets, InspectionSecurity? security = null)
    {
        var analyzer = new PacketAnalyzer(packetLimit, security);
        ignoredLines = 0;
        foreach (var (runs, isByteDump) in LogTextExtractor.ReadLines(text, cancellationToken))
        {
            bool found = false;
            foreach (var input in runs)
                found |= analyzer.Feed(input, fromText: true, isByteDump);
            if (!found) ignoredLines++;
        }
        analyzer.Finish();
        totalPackets = analyzer.TotalPackets;
        return analyzer.Snapshot();
    }

    public IReadOnlyList<InspectedPacket> Snapshot() => packetOrder.Select(id => packets[id]).ToArray();

    public void Feed(InspectionInput input) => Feed(input, fromText: false, isByteDump: false);

    private bool Feed(InspectionInput input, bool fromText, bool isByteDump)
    {
        if (input.Bytes.Length == 0) return false;
        string key = $"{input.SessionId}|{input.Direction}|{input.Framing}";
        if (!streams.TryGetValue(key, out var stream)) streams[key] = stream = new();
        if (fromText && stream.Bytes is [0x7E] && input.Bytes[0] != 0x7E && (input.Bytes[0] & 0xF0) != 0xA0)
            Consume(stream, 1);
        if (fromText && stream.Bytes.Length > 0 && !isByteDump && input.Bytes.Length < 4 &&
            input.Bytes[0] != 0x7E && !IsWrapperStart(input.Bytes))
            return false;
        if (fromText && stream.PendingId != 0 && stream.Bytes[0] is not (0 or 0x7E) &&
            IsValidFrameStart(input.Bytes, includeWrapper: true))
            FlushIncomplete(stream);
        // An explicit APDU label delimits a new message, unlike arbitrary transport fragments.
        if (input.ExplicitApdu && stream.Bytes.Length > 0) FlushIncomplete(stream);
        int oldLength = stream.Bytes.Length;
        if (oldLength + input.Bytes.Length > MaxMessageBytes + 65536)
        {
            FlushIncomplete(stream, "Превышен предел буфера пакета (1 МиБ).");
            oldLength = 0;
        }
        stream.Sources.Add(new(oldLength, input.Bytes.Length, input));
        stream.Bytes = [.. stream.Bytes, .. input.Bytes];
        int offset = 0;
        bool found = false, aligned = true;
        while (offset < stream.Bytes.Length)
        {
            var remaining = stream.Bytes.AsSpan(offset);
            if (remaining[0] == 0x7E && (remaining.Length == 1 || remaining[1] == 0x7E))
            {
                if (remaining.Length == 1) break; // May be the opening flag of the next frame.
                offset++;
                continue;
            }
            if (remaining[0] == 0x7E)
            {
                bool type3 = (remaining[1] & 0xF0) == 0xA0;
                if (remaining.Length < 3 && (!fromText || type3)) break;
                if (fromText && !type3 && (!aligned || !isByteDump))
                {
                    offset++;
                    continue;
                }
                int length = remaining.Length >= 3 ? ((remaining[1] & 7) << 8) | remaining[2] : 0;
                if (type3 && length >= 7)
                {
                    found = aligned = true;
                    if (remaining.Length < length + 2 || remaining[length + 1] != 0x7E)
                    {
                        int recovered = FindValidFrameStart(stream.Bytes.AsMemory(offset), includeWrapper: fromText);
                        if (recovered > 0)
                        {
                            ReadHdlc(MakePacket(stream, offset, recovered, "HDLC"), input.SessionId,
                                "Перед следующим корректным кадром обнаружены неполные или повреждённые данные.", hasError: true);
                            offset += recovered;
                            continue;
                        }
                        if (remaining.Length < length + 2) break;

                        var following = remaining[(length + 1)..];
                        bool startsAnotherPacket = IsWrapperStart(following) ||
                            (input.Framing != "HDLC" && (IsApduStart(following[0]) || following[0] is 0xE6 or 0xFF));
                        int count = length + 1;
                        if (!startsAnotherPacket && HasValidHdlcBody(stream.Bytes.AsMemory(offset, count))) count++;
                        ReadHdlc(MakePacket(stream, offset, count, "HDLC"), input.SessionId,
                            "На ожидаемой позиции отсутствует конечный флаг 7E.", hasError: true);
                        offset += count;
                        continue;
                    }
                    ReadHdlc(MakePacket(stream, offset, length + 2, "HDLC"), input.SessionId);
                    offset += length + 1; // Closing flag can also open the next frame.
                    continue;
                }
                if (fromText && !isByteDump)
                {
                    offset++;
                    aligned = false;
                    continue;
                }
                int next = remaining[1..].IndexOf((byte)0x7E);
                int recoveredStart = fromText ? FindValidFrameStart(stream.Bytes.AsMemory(offset), includeWrapper: true) : -1;
                int badLength = recoveredStart > 0 ? recoveredStart : next >= 0 ? next + 1 : remaining.Length;
                Put(MakePacket(stream, offset, badLength, "HDLC") with
                {
                    Kind = "HDLC · неверный заголовок", HasError = true,
                    Diagnostic = "Ожидался HDLC format type 3 с допустимой длиной.",
                    Fields = [InspectionField.At("Неразобранный HDLC", "Неверный заголовок", 0, badLength,
                        InspectionField.At("Frame format", type3 ? $"Недопустимая длина {length}" : $"Недопустимый тип 0x{remaining[1] >> 4:X}",
                            1, type3 ? 2 : 1) with { IsError = true })]
                });
                found = true;
                offset += badLength;
                continue;
            }
            bool wrapperHint = input.Framing == "Wrapper";
            if (wrapperHint || IsWrapperStart(remaining) || remaining.Length == 1 && remaining[0] == 0 &&
                (!fromText || aligned && isByteDump && !found))
            {
                if (remaining.Length < 8 && (!fromText || aligned && isByteDump)) break;
                if (remaining.Length < 8) { offset++; aligned = false; continue; }
                int length = BinaryPrimitives.ReadUInt16BigEndian(remaining[6..]);
                if (IsWrapperStart(remaining) && (!fromText || length > 0 && (
                    aligned && isByteDump || remaining.Length > 8 && IsApduStart(remaining[8]))))
                {
                    if (remaining.Length < 8 + length)
                    {
                        int recovered = fromText ? FindValidFrameStart(stream.Bytes.AsMemory(offset), includeWrapper: true) : -1;
                        if (recovered < 0) break;
                        if (aligned && isByteDump || stream.PendingId != 0)
                        {
                            Put(MakePacket(stream, offset, recovered, "Wrapper") with
                            {
                                Kind = "Wrapper · повреждённая длина / обрыв", HasError = true, IsIncomplete = true,
                                Diagnostic = "Граница восстановлена по следующему корректному кадру.",
                                Fields = [InspectionField.At("Доступные байты", "Неполный пакет", 0, recovered)]
                            });
                            found = true;
                        }
                        offset += recovered;
                        aligned = true;
                        continue;
                    }
                    ReadWrapper(MakePacket(stream, offset, 8 + length, "Wrapper"), input.SessionId);
                    found = aligned = true;
                    offset += 8 + length;
                    continue;
                }
            }
            if (input.Framing is not ("HDLC" or "Wrapper") && (!fromText || aligned))
            {
                bool startsLlc = remaining[0] is 0xE6 or 0xFF;
                if (startsLlc && remaining.Length < 4 && !fromText) break;
                bool hasLlc = remaining.Length >= 4 && LlcDirection(remaining) != "?";
                if (hasLlc || IsApduStart(remaining[0]))
                {
                    int headerLength = hasLlc ? 3 : 0;
                    var decoded = new ApduCodec().Decode(new ReadOnlySequence<byte>(stream.Bytes.AsMemory(offset + headerLength)));
                    bool allowPartial = isByteDump || stream.PendingId != 0;
                    if (fromText && decoded.Status != DecodeStatus.Done && (!allowPartial || found))
                    {
                        offset++;
                        aligned = false;
                        continue;
                    }
                    if (decoded.Status == DecodeStatus.NeedMoreData) break;
                    int count = decoded.Status == DecodeStatus.Done ? checked((int)decoded.Consumed) + headerLength : remaining.Length;
                    var packet = MakePacket(stream, offset, count, hasLlc ? "LLC / APDU" : "APDU");
                    var payload = MappedPayload.Contiguous(packet.Bytes, 0, count);
                    string scope = Scope(input.SessionId, "APDU");
                    if (hasLlc) ReadLlc(packet, payload, scope, input.Direction, []);
                    else ReadApdu(packet, payload, scope, input.Direction, []);
                    found = true;
                    offset += count;
                    continue;
                }
            }
            if (fromText)
            {
                aligned = false;
                offset++;
                continue;
            }
            int noiseLength = 1;
            while (noiseLength < remaining.Length && remaining[noiseLength] != 0x7E &&
                   !(remaining[noiseLength] == 0 && noiseLength + 1 < remaining.Length && remaining[noiseLength + 1] == 1)) noiseLength++;
            Put(MakePacket(stream, offset, noiseLength, "?") with
            {
                Kind = "Нераспознанные байты", HasError = true,
                Diagnostic = "Не удалось определить границы HDLC, Wrapper или DLMS APDU.",
                Fields = [InspectionField.At("Исходные байты", "Неизвестный формат", 0, noiseLength)]
            });
            offset += noiseLength;
        }
        Consume(stream, offset);
        if (fromText && stream.Bytes.Length == 1 && stream.Bytes[0] == 0x7E)
            return found || isByteDump;
        if (stream.Bytes.Length > 1 || stream.Bytes.Length == 1 && stream.Bytes[0] != 0x7E)
        {
            bool isHdlc = stream.Bytes is [0x7E, >= 0xA0 and <= 0xAF, ..];
            var pending = MakePacket(stream, 0, stream.Bytes.Length, isHdlc ? "HDLC" : input.Framing);
            stream.PendingId = pending.Id;
            if (isHdlc)
            {
                ReadHdlc(pending, input.SessionId, "Не хватает байтов; ожидается продолжение.");
            }
            else
            {
                Put(pending with
                {
                    Kind = "Неполный пакет", IsIncomplete = true,
                    Diagnostic = "Не хватает байтов; ожидается продолжение.",
                    Fields = [InspectionField.At("Доступные байты", "Неполный пакет", 0, pending.Bytes.Length)]
                });
            }
            found = true;
        }
        return found;
    }

    public void Finish()
    {
        foreach (var stream in streams.Values) FlushIncomplete(stream);
        foreach (var transfer in segments.Values)
            foreach (var part in transfer.Parts) Annotate(part.Packet.Id, "Не хватает заключительного HDLC-сегмента.", true);
        foreach (var transfer in blocks.Values)
            foreach (var part in transfer.Parts) Annotate(part.Packet.Id, "Не хватает заключительного DLMS-блока.", true);
        foreach (var request in requests.Values)
            Annotate(request.PacketId, "Ответ в логе не найден.");
    }

    private void ReadHdlc(InspectedPacket packet, int session, string? incompleteDiagnostic = null, bool hasError = false)
    {
        var bytes = packet.Bytes;
        bool incomplete = incompleteDiagnostic is not null;
        bool segmented = (bytes[1] & 8) != 0;
        var fields = new List<InspectionField> { InspectionField.At("Начальный флаг", "7E", 0, 1) };
        int declaredLength = bytes.Length >= 3 ? ((bytes[1] & 7) << 8) | bytes[2] : 0;
        int length = incomplete && hasError ? VerifyHdlcLength(bytes, declaredLength) : declaredLength;
        bool badLength = declaredLength != length;
        string lengthText = bytes.Length < 3 ? "длина неполная" : badLength ? $"длина {declaredLength}, фактически {length}" : $"длина {length}";
        fields.Add(InspectionField.At("Frame format",
            $"{lengthText} · segmented={segmented}",
            1, Math.Min(2, bytes.Length - 1),
            InspectionField.At("Segmentation bit", $"{segmented} · mask 0x08", 1, 1)) with { IsError = badLength });

        string controlName = "заголовок";
        var payloadFields = new List<InspectionField>();
        int fcs = length - 1;
        int headerEnd = Math.Min(bytes.Length, fcs);
        int position = 3;
        var destination = ReadAddress(bytes, ref position, headerEnd, headerEnd == fcs, "Destination", fields);
        var source = destination is null ? null : ReadAddress(bytes, ref position, headerEnd, headerEnd == fcs, "Source", fields);
        if (destination is null || source is null || position >= headerEnd)
        {
            Put(Describe() with
            {
                HasError = !incomplete || hasError || fields.Any(field => field.IsError),
                Diagnostic = incompleteDiagnostic ?? "Неполный заголовок HDLC."
            });
            return;
        }

        if (fields[^2].ByteCount != 1 && fields[^1].ByteCount != 1)
        {
            fields[^2] = fields[^2] with { IsError = true };
            fields[^1] = fields[^1] with { IsError = true };
        }
        byte control = bytes[position++];
        controlName = ControlName(control);
        int controlFieldIndex = fields.Count;
        fields.Add(InspectionField.At("Control", $"0x{control:X2} · {controlName}", position - 1, 1));
        int infoStart = position;
        int infoLength = 0;
        if (fcs - position is 1 or 2)
            fields[1] = fields[1] with { IsError = true };
        if (fcs - position > 2)
        {
            int hcsLength = Math.Min(2, headerEnd - position);
            AddChecksum("HCS", position, hcsLength);
            infoStart = position + 2;
            infoLength = Math.Max(0, headerEnd - infoStart);
            if (infoLength > 0)
                fields.Add(InspectionField.At("Information",
                    headerEnd == fcs ? $"{infoLength} байт" : $"{infoLength} / {fcs - infoStart} байт", infoStart, infoLength));
        }
        AddChecksum("FCS", fcs, Math.Clamp(bytes.Length - fcs, 0, 2));
        if (!incomplete)
            fields.Add(InspectionField.At("Конечный флаг", "7E", length + 1, 1));
        else if (hasError && bytes.Length > length + 1 && !fields.Any(field => field.IsError))
            fields.Add(InspectionField.At("Конечный флаг", $"0x{bytes[length + 1]:X2} · ожидался 7E", length + 1, 1) with { IsError = true });

        string scope = Scope(session, $"HDLC:{Pair(source, destination)}");
        string segmentKey = $"{scope}|{source}";
        if (incompleteDiagnostic is not null)
        {
            if (infoLength > 0)
            {
                bool carriesLlc = (control & HdlcFrameFormat.InformationTypeMask) == 0 ||
                    (control & HdlcFrameFormat.ControlWithoutPollFinalMask) == HdlcFrameFormat.UnnumberedInformationControl;
                if (!carriesLlc)
                {
                    payloadFields.Add(ReadUaParameters(bytes, infoStart, infoLength));
                }
                else if (!segments.ContainsKey(segmentKey))
                {
                    var preview = MappedPayload.Contiguous(bytes, infoStart, infoLength);
                    string direction = LlcDirection(preview.Bytes);
                    if (direction != "?" || preview.Bytes is [0xE6 or 0xFF] or [0xE6 or 0xFF, 0xE6 or 0xE7])
                        payloadFields.Add(LlcField(preview));
                    if (direction != "?")
                    {
                        if (packet.Direction == "?") packet = packet with { Direction = direction };
                        if (infoLength > 3)
                            payloadFields.Add(ApduFieldDecoder.Decode(preview.Slice(3, infoLength - 3), inspectPrefix: true).Field);
                    }
                }
            }
            string diagnostic = !hasError && bytes.Length == length + 1
                ? "Получено тело HDLC-кадра; ожидается конечный флаг 7E."
                : incompleteDiagnostic;
            Put(Describe() with { Diagnostic = diagnostic, HasError = hasError || fields.Any(field => field.IsError) });
            return;
        }

        packet = Describe();
        var hdlc = packet.Fields[0];
        var result = new HdlcCodec().Decode(new ReadOnlySequence<byte>(bytes));
        if (result.Status != DecodeStatus.Done || result.Value is not { } frame)
        {
            ClearScope(scope);
            Put(packet with { HasError = true, Diagnostic = $"HDLC: {result.Error ?? result.Status.ToString()}" });
            return;
        }

        InspectedPacket Describe() => packet with
        {
            Kind = $"HDLC {controlName}",
            IsIncomplete = incomplete,
            Fields = [InspectionField.At("HDLC", controlName, 0, bytes.Length, fields.ToArray()), .. payloadFields]
        };

        void AddChecksum(string name, int offset, int count)
        {
            if (count == 0) return;
            bool mismatch = count == 2 && ReadCrc(bytes, offset) != HdlcChecksum.Compute(bytes.AsSpan(1, offset - 1));
            string value = count < 2 ? "Получен 1 из 2 байтов" : mismatch ? "CRC не совпадает" : "OK";
            fields.Add(InspectionField.At(name, value, offset, count) with { IsError = mismatch && !badLength });
        }

        segments.TryGetValue(segmentKey, out var transfer);
        if (packet.Direction == "?")
        {
            string direction = (control & 0xEF) switch
            {
                0x83 or 0x43 => "TX", // SNRM / DISC
                0x63 or 0x0F or 0x87 => "RX", // UA / DM / FRMR
                _ => "?"
            };
            if (frame.IsInformation || frame.IsUnnumberedInformation)
                direction = transfer is null ? LlcDirection(frame.Information.AsSpan()) : transfer.Parts[0].Packet.Direction;
            if (direction == "?")
            {
                if (frame.Source.Length == 1 && frame.Destination.Length > 1) direction = "TX";
                else if (frame.Destination.Length == 1 && frame.Source.Length > 1) direction = "RX";
            }
            packet = packet with { Direction = direction };
        }
        if (!frame.IsInformation && !frame.IsUnnumberedInformation)
        {
            if (!frame.Information.IsEmpty)
            {
                var parameters = ReadUaParameters(packet.Bytes, infoStart, frame.Information.Length);
                packet = packet with { Fields = [hdlc, parameters] };
            }
            if ((control & 0xEF) == 0x63)
                packet = InspectNegotiation(packet, scope, source, frame);
            if ((control & 0xEF) is 0x83 or 0x43 or 0x63)
                ClearScope(scope);
            if ((control & 0xEF) == 0x83)
                packet = RememberProposal(packet, scope, source);
            else if ((control & 0xEF) is 0x0F or 0x87)
                pendingSnrm.Remove(scope);
            Put(packet);
            return;
        }
        var payload = MappedPayload.Contiguous(bytes, infoStart, frame.Information.Length);
        if (transfer is null && !frame.Segmented)
        {
            ReadLlc(packet, payload, scope, source, [hdlc]);
            return;
        }
        if (transfer is null) segments[segmentKey] = transfer = new();
        if (transfer.Parts.Count > 0 && frame.SendSequence != transfer.ExpectedSequence)
        {
            // A captured retransmission is not a second segment.
            var previous = transfer.Parts[^1];
            if (frame.SendSequence == (transfer.ExpectedSequence + 7) % 8 && payload.Bytes.AsSpan().SequenceEqual(previous.Payload.Bytes))
            {
                Put(packet with { Diagnostic = $"Повтор HDLC-сегмента № {previous.Packet.Id}.", RelatedPacketIds = [previous.Packet.Id] });
                return;
            }
            foreach (var part in transfer.Parts) Annotate(part.Packet.Id, "Нарушен порядок HDLC-сегментов.", true);
            segments.Remove(segmentKey);
            fields[controlFieldIndex] = fields[controlFieldIndex] with { IsError = true };
            Put(Describe() with { HasError = true, Diagnostic = "Нарушен порядок HDLC-сегментов; APDU не собран." });
            return;
        }
        transfer.ByteCount += payload.Bytes.Length;
        if (transfer.ByteCount > MaxMessageBytes || transfer.Parts.Count >= 4096)
        {
            segments.Remove(segmentKey);
            Put(packet with { HasError = true, Diagnostic = "Превышен предел сборки HDLC (1 МиБ / 4096 сегментов)." });
            return;
        }
        transfer.ExpectedSequence = (frame.SendSequence + 1) & 7;
        packet = packet with { Diagnostic = frame.Segmented ? "HDLC-сегмент; ожидается продолжение." : "Последний HDLC-сегмент.", IsIncomplete = frame.Segmented };
        Put(packet);
        transfer.Parts.Add((packet, payload));
        if (frame.Segmented) return;
        segments.Remove(segmentKey);
        var (assembled, mapped) = Combine(transfer.Parts, InspectedPacket.AssembledHdlcFraming);
        ReadLlc(assembled, mapped, scope, source, assembled.Fields);
        LinkParts(transfer.Parts.Select(p => p.Packet.Id), assembled.Id, "HDLC APDU собран");
    }

    private void ReadWrapper(InspectedPacket packet, int session)
    {
        var bytes = packet.Bytes;
        ushort source = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2));
        ushort destination = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4));
        var header = InspectionField.At("Wrapper", "version 1", 0, 8,
            InspectionField.At("Version", "1", 0, 2),
            InspectionField.At("Source wPort", source.ToString(CultureInfo.InvariantCulture), 2, 2),
            InspectionField.At("Destination wPort", destination.ToString(CultureInfo.InvariantCulture), 4, 2),
            InspectionField.At("Payload length", (bytes.Length - 8).ToString(CultureInfo.InvariantCulture), 6, 2));
        ReadApdu(packet, MappedPayload.Contiguous(bytes, 8, bytes.Length - 8), Scope(session, $"Wrapper:{Pair(source.ToString(), destination.ToString())}"),
            source.ToString(CultureInfo.InvariantCulture), [header]);
    }

    private void ReadLlc(InspectedPacket packet, MappedPayload payload, string scope, string sender, IReadOnlyList<InspectionField> outer)
    {
        string direction = LlcDirection(payload.Bytes);
        if (direction == "?")
        {
            Put(packet with { HasError = true, Diagnostic = "Нет корректного LLC-заголовка; возможно, начало APDU отсутствует в логе.",
                Fields = payload.Bytes.Length == 0 ? outer : [.. outer, LlcField(payload)] });
            return;
        }
        if (packet.Direction == "?") packet = packet with { Direction = direction };
        ReadApdu(packet, payload.Slice(3, payload.Bytes.Length - 3), scope, sender, [.. outer, LlcField(payload)]);
    }

    private static InspectionField LlcField(MappedPayload payload)
    {
        var bytes = payload.Bytes;
        var fields = new List<InspectionField> { ByteField("Destination LSAP", 0, bytes[0] is 0xE6 or 0xFF) };
        if (bytes.Length >= 2) fields.Add(ByteField("Source LSAP", 1, bytes[1] is 0xE6 or 0xE7));
        if (bytes.Length >= 3) fields.Add(ByteField("Quality", 2, bytes[2] == 0));
        string label = fields.Any(field => field.IsError) ? "Неверный заголовок" :
            bytes.Length < 3 ? "Неполный заголовок" : bytes[1] == 0xE7 ? "response" : "command";
        return payload.Field("LLC", label, 0, Math.Min(3, bytes.Length), fields.ToArray());

        InspectionField ByteField(string name, int offset, bool valid) =>
            payload.Field(name, $"0x{bytes[offset]:X2}", offset, 1) with { IsError = !valid };
    }

    private void ReadApdu(InspectedPacket packet, MappedPayload payload, string scope, string sender, IReadOnlyList<InspectionField> outer)
    {
        if (payload.Bytes.Length == 0)
        {
            Put(packet with { HasError = true, Diagnostic = "Пустой APDU.", Fields = outer });
            return;
        }
        var inspection = ApduFieldDecoder.Decode(payload);
        if (inspection.Kind == "Защищённый DLMS APDU" && security is not null && payload.Offsets.Any(offset => offset >= 0))
        {
            try
            {
                string direction = packet.Direction is "TX" or "RX" ? packet.Direction : sender is "TX" or "RX" ? sender : ApduDirection(payload.Bytes[0]);
                byte[] clear = security.Unprotect(payload.Bytes, direction);
                var decoded = new MappedPayload(clear, Enumerable.Repeat(-1, clear.Length).ToArray());
                ReadApdu(packet with { Direction = direction }, decoded, scope, sender,
                    [.. outer, inspection.Field, new InspectionField("Расшифрованный APDU", Convert.ToHexString(clear), [], [])]);
                return;
            }
            catch (Exception error) when (error is System.Security.Cryptography.CryptographicException or InvalidOperationException or ArgumentException)
            {
                inspection = inspection with { Diagnostic = $"Не удалось расшифровать APDU: {error.Message}", HasError = true };
            }
        }
        if (packet.Direction == "?") packet = packet with { Direction = ApduDirection(payload.Bytes[0]) };
        if (sender == "?") sender = packet.Direction;
        packet = packet with { Kind = inspection.Kind, Fields = [.. outer, inspection.Field],
            Diagnostic = inspection.Diagnostic, HasError = inspection.HasError };
        switch (inspection.Apdu)
        {
            case AcseApdu acse:
                ClearScope(scope);
                if (acse.Kind == AcseKind.Aare)
                    packet = packet with { Diagnostic = $"Association result: {acse.Result?.ToString() ?? "нет"}; diagnostic: {acse.Diagnostic?.Code.ToString() ?? "нет"}",
                        HasError = acse.Result is not (null or 0) };
                break;
            case LnRequest request:
                var op = request.Operation;
                var target = new InspectionTarget(op.ClassId, op.LogicalName.ToString(), op.Index, op.Kind == CosemOperationKind.Invoke);
                string requestKey = RequestKey(scope, op.Kind, request.InvokeIdAndPriority);
                string signature = Convert.ToHexString(payload.Bytes);
                bool ambiguous = requests.TryGetValue(requestKey, out var existing) &&
                    (existing.Ambiguous || existing.Signature != signature || requestSenders.GetValueOrDefault(requestKey) != sender);
                if (existing is not null)
                    Annotate(existing.PacketId, ambiguous ? "Invoke ID повторно использован до ответа; связь неоднозначна." : "Запрос повторён до получения ответа.");
                requests[requestKey] = new(packet.Id, target, signature, ambiguous);
                packet = packet with { Target = target, DataValue = op.Value, Selection = op.Selection,
                    ValueText = op.Value is null ? "" : DlmsDisplay.Value(op.Value),
                    Diagnostic = ambiguous ? "Неоднозначный Invoke ID: ответ не будет привязан к OBIS." : packet.Diagnostic };
                // sender is scoped alongside invoke IDs, so traffic from a different peer cannot match.
                requestSenders[requestKey] = sender;
                if (op.Kind == CosemOperationKind.Write && target.ClassId is 3 or 4 or 5 &&
                    target.Index == (target.ClassId == 5 ? 4 : 3))
                    scalers.Remove($"{scope}|{target.ClassId}|{target.Obis}");
                blocks.Remove(requestKey);
                break;
            case LnResponse response:
                string responseKey = RequestKey(scope, response.Kind, response.InvokeIdAndPriority);
                packet = MatchResponse(packet, responseKey, sender, true);
                packet = packet with { DataValue = response.Result.Value, ResultCode = response.Result.Error,
                    ReturnDataError = response.ReturnDataError,
                    ValueText = response.Result.Value is { } value ? DlmsDisplay.Value(value) : response.Result.Error.ToString(),
                    HasError = packet.HasError || response.Result.Error != CosemResultCode.Success || response.ReturnDataError.HasValue };
                if (response.Result.Error != CosemResultCode.Success)
                    packet = packet with { Diagnostic = Join(packet.Diagnostic, $"Ошибка прибора: {response.Result.Error}") };
                if (response.ReturnDataError is { } returnedError)
                    packet = packet with { Diagnostic = Join(packet.Diagnostic, $"Ошибка return data: {returnedError}") };
                packet = InterpretValue(packet, scope);
                if (response.Kind == CosemOperationKind.Read)
                    packet = DescribeAssociationObjects(packet, payload, inspection.DataOffset);
                break;
            case GetNextRequest next:
                packet = packet with { IsBlockContinuation = true };
                string nextKey = RequestKey(scope, CosemOperationKind.Read, next.InvokeIdAndPriority);
                if (requests.TryGetValue(nextKey, out var ongoing) && !ongoing.Ambiguous)
                    packet = packet with { Target = ongoing.Target,
                        RelatedPacketIds = packet.RelatedPacketIds.Append(ongoing.PacketId).Distinct().ToArray() };
                break;
            case GetBlockResponse block:
                string blockKey = RequestKey(scope, CosemOperationKind.Read, block.InvokeIdAndPriority);
                packet = MatchResponse(packet, blockKey, sender, false) with { ResultCode = block.Error };
                Put(packet);
                ReadBlock(packet, block, inspection.DataOffset, payload, blockKey, scope);
                return;
            case DataNotification notification:
                packet = packet with { DataValue = notification.Body, ValueText = DlmsDisplay.Value(notification.Body),
                    Diagnostic = "Уведомление: OBIS определяется только при наличии описания структуры данных." };
                break;
        }
        Put(packet);
    }

    private readonly Dictionary<string, string> requestSenders = [];

    private InspectedPacket MatchResponse(InspectedPacket packet, string key, string sender, bool complete)
    {
        if (!requests.TryGetValue(key, out var request))
            return packet with { Diagnostic = Join(packet.Diagnostic, "Запрос не найден; OBIS неизвестен.") };
        if (requestSenders.GetValueOrDefault(key) is { } originalSender && sender != "?" && originalSender == sender)
            return packet with { Diagnostic = Join(packet.Diagnostic, "Ответ имеет то же направление / источник, что и запрос; связь не установлена.") };
        if (complete) { requests.Remove(key); requestSenders.Remove(key); }
        if (request.Ambiguous)
            return packet with { HasAmbiguousRequest = true, Diagnostic = Join(packet.Diagnostic, "Неоднозначный Invoke ID; OBIS не определён.") };
        Link(request.PacketId, packet.Id);
        return packet with { Target = request.Target,
            RelatedPacketIds = packet.RelatedPacketIds.Append(request.PacketId).Distinct().ToArray() };
    }

    private void ReadBlock(InspectedPacket packet, GetBlockResponse block, int dataOffset, MappedPayload payload, string key, string scope)
    {
        if (block.Error.HasValue)
        {
            Annotate(packet.Id, $"Ошибка блока: {block.Error}", true);
            blocks.Remove(key); requests.Remove(key); requestSenders.Remove(key);
            return;
        }
        if (!blocks.TryGetValue(key, out var transfer))
        {
            if (block.BlockNumber != 1)
            {
                Annotate(packet.Id, "Начало блочного ответа отсутствует; значение не собрано.", true);
                return;
            }
            blocks[key] = transfer = new();
        }
        if (block.BlockNumber != transfer.Expected || dataOffset < 0 || transfer.ByteCount + block.Data.Length > MaxMessageBytes || transfer.Parts.Count >= 4096)
        {
            if (transfer.Parts.Count > 0 && block.BlockNumber == transfer.Expected - 1 &&
                block.Data.AsSpan().SequenceEqual(transfer.Parts[^1].Payload.Bytes))
            {
                Annotate(packet.Id, $"Повтор DLMS-блока из пакета № {transfer.Parts[^1].Packet.Id}.");
                return;
            }
            foreach (var part in transfer.Parts) Annotate(part.Packet.Id, "Сборка прервана: нарушен порядок DLMS-блоков.", true);
            blocks.Remove(key); requests.Remove(key); requestSenders.Remove(key);
            Annotate(packet.Id, "Нарушен порядок или превышен предел DLMS-блоков; значение не собрано.", true);
            return;
        }
        transfer.ByteCount += block.Data.Length;
        transfer.Expected++;
        transfer.Parts.Add((packet, payload.Slice(dataOffset, block.Data.Length)));
        if (!block.LastBlock)
        {
            Annotate(packet.Id, $"DLMS-блок {block.BlockNumber}; ожидается продолжение.", incomplete: true);
            return;
        }
        blocks.Remove(key); requests.Remove(key); requestSenders.Remove(key);
        var (assembled, mapped) = Combine(transfer.Parts, InspectedPacket.AssembledValueFraming);
        assembled = assembled with { Target = packet.Target, HasAmbiguousRequest = packet.HasAmbiguousRequest };
        var decoded = new AxdrCodec().Decode(new ReadOnlySequence<byte>(mapped.Bytes));
        if (decoded.Status == DecodeStatus.Done && decoded.Consumed == mapped.Bytes.Length && decoded.Value is { } value)
        {
            try
            {
                assembled = assembled with { Fields = [.. assembled.Fields, ApduFieldDecoder.DecodeValue(mapped, value)] };
            }
            catch (InvalidDataException error)
            {
                assembled = assembled with { Diagnostic = error.Message };
            }
            assembled = InterpretValue(assembled with { ResultCode = CosemResultCode.Success, DataValue = value, ValueText = DlmsDisplay.Value(value) }, scope);
            assembled = DescribeAssociationObjects(assembled, mapped, 0);
        }
        else assembled = assembled with { HasError = true, Diagnostic = $"Не удалось декодировать собранное значение: {decoded.Status} {decoded.Error}" };
        Put(assembled);
        LinkParts(transfer.Parts.Select(p => p.Packet.Id), assembled.Id, "DLMS-значение собрано");
    }

    private static InspectedPacket DescribeAssociationObjects(InspectedPacket packet, MappedPayload payload, int dataOffset)
    {
        if (packet.HasError || packet.Target is not
            { ClassId: CosemClassIds.AssociationLn, Index: AssociationLnMembers.Attributes.ObjectList } ||
            packet.DataValue is not { Type: DlmsType.Array } list)
            return packet;

        // The compact list uses the decoded array even when the detailed field tree exceeds its limit.
        var objects = new InspectionField(InspectionField.AssociationObjectsName,
            list.Items.Length.ToString(CultureInfo.InvariantCulture),
            dataOffset < 0 ? [] : payload.Ranges(dataOffset, payload.Bytes.Length - dataOffset), [])
        {
            DecodedValue = list
        };
        return packet with { Fields = [objects, .. packet.Fields] };
    }

    private InspectedPacket InterpretValue(InspectedPacket packet, string scope)
    {
        if (packet.Target is not { } target || packet.DataValue is not { } value || packet.HasError) return packet;
        string key = $"{scope}|{target.ClassId}|{target.Obis}";
        int scalerAttribute = target.ClassId == 5 ? 4 : 3;
        if (target.ClassId is 3 or 4 or 5 && target.Index == scalerAttribute &&
            value.Type == DlmsType.Structure && value.Items.Length == 2 &&
            value.Items[0].Type == DlmsType.Int8 && value.Items[1].Type == DlmsType.Enum)
            scalers[key] = ((sbyte)value.Items[0].AsInt64(), (byte)value.Items[1].AsUInt64());
        if ((target.Index == 2 || target.ClassId == 5 && target.Index == 3) && target.ClassId is 3 or 4 or 5 && scalers.TryGetValue(key, out var scaler) &&
            value.Type is DlmsType.Int8 or DlmsType.UInt8 or DlmsType.Int16 or DlmsType.UInt16 or DlmsType.Int32 or DlmsType.UInt32 or DlmsType.Int64 or DlmsType.UInt64 or DlmsType.Float32 or DlmsType.Float64)
        {
            double number = Convert.ToDouble(value.Value, CultureInfo.InvariantCulture) * Math.Pow(10, scaler.Scaler);
            string unit = scaler.Unit switch { 27 => "Вт", 28 => "ВА", 29 => "вар", 30 => "Вт·ч", 31 => "ВА·ч", 32 => "вар·ч", 33 => "А", 35 => "В", 44 => "Гц", _ => $"unit={scaler.Unit}" };
            packet = packet with { ValueText = $"{number.ToString("G12", CultureInfo.InvariantCulture)} {unit}\nИсходное: {DlmsDisplay.Value(value)} · scaler {scaler.Scaler} (из предыдущего ответа)" };
        }
        return packet;
    }

    private (InspectedPacket Packet, MappedPayload Payload) Combine(List<(InspectedPacket Packet, MappedPayload Payload)> parts, string kind)
    {
        int total = parts.Sum(p => p.Packet.Bytes.Length);
        var raw = new byte[total];
        var data = new List<byte>();
        var offsets = new List<int>();
        var sourceFields = new List<InspectionField>(parts.Count);
        int shift = 0;
        foreach (var part in parts)
        {
            part.Packet.Bytes.CopyTo(raw, shift);
            data.AddRange(part.Payload.Bytes);
            offsets.AddRange(part.Payload.Offsets.Select(offset => offset < 0 ? -1 : offset + shift));
            sourceFields.Add(InspectionField.At($"Исходный пакет № {part.Packet.Id}", part.Packet.Kind, shift, part.Packet.Bytes.Length));
            shift += part.Packet.Bytes.Length;
        }
        long id = NewId();
        var first = parts[0].Packet;
        var sourceIds = parts.Select(p => p.Packet.Id).ToArray();
        var packet = new InspectedPacket(id, first.Direction, first.Timestamp, kind, raw,
            string.Join("; ", parts.Select(p => p.Packet.Origin).Distinct()),
            string.Join(Environment.NewLine, parts.Select(p => p.Packet.SourceText).Distinct()))
        {
            Kind = kind,
            Fields = [new(InspectedPacket.AssemblySourcesFieldName, parts.Count.ToString(CultureInfo.InvariantCulture), [], sourceFields)],
            RelatedPacketIds = sourceIds, AssemblySourcePacketIds = sourceIds,
            Diagnostic = "Байты исходных пакетов показаны последовательно; поля могут занимать несколько диапазонов."
        };
        return (packet, new(data.ToArray(), offsets.ToArray()));
    }

    private void LinkParts(IEnumerable<long> ids, long assembledId, string message)
    {
        foreach (long id in ids)
        {
            if (!packets.TryGetValue(id, out var packet)) continue;
            Put(packet with { RelatedPacketIds = packet.RelatedPacketIds.Append(assembledId).Distinct().ToArray(),
                IsIncomplete = false, Diagnostic = $"{message} в № {assembledId}." });
        }
    }

    private void ClearScope(string scope)
    {
        pendingSnrm.Remove(scope);
        foreach (var key in blocks.Keys.Where(k => k.StartsWith(scope + "|", StringComparison.Ordinal)).ToArray())
        {
            foreach (var part in blocks[key].Parts) Annotate(part.Packet.Id, "Сборка DLMS-блоков прервана сменой ассоциации.", true);
            blocks.Remove(key);
        }
        foreach (var key in requests.Keys.Where(k => k.StartsWith(scope + "|", StringComparison.Ordinal)).ToArray())
        {
            Annotate(requests[key].PacketId, "Ассоциация / HDLC-соединение изменилось до получения ответа.");
            requests.Remove(key); requestSenders.Remove(key); blocks.Remove(key);
        }
        foreach (var key in scalers.Keys.Where(k => k.StartsWith(scope + "|", StringComparison.Ordinal)).ToArray()) scalers.Remove(key);
        foreach (var key in segments.Keys.Where(k => k.StartsWith(scope + "|", StringComparison.Ordinal)).ToArray())
        {
            foreach (var part in segments[key].Parts) Annotate(part.Packet.Id, "HDLC-сборка прервана переустановкой соединения.", true);
            segments.Remove(key);
        }
    }

    private InspectedPacket MakePacket(StreamBuffer stream, int offset, int length, string framing)
    {
        var sources = stream.Sources.Where(s => s.Offset < offset + length && s.Offset + s.Length > offset).ToArray();
        var input = sources[0].Input;
        long id = stream.PendingId != 0 ? stream.PendingId : NewId();
        stream.PendingId = 0;
        return new(id, input.Direction, input.Timestamp, framing, stream.Bytes.AsSpan(offset, length).ToArray(),
            string.Join("; ", sources.Select(s => s.Input.Origin).Distinct()),
            string.Join(Environment.NewLine, sources.Select(s => s.Input.SourceText).Distinct()));
    }

    private static void Consume(StreamBuffer stream, int length)
    {
        if (length == 0) return;
        stream.Bytes = stream.Bytes.AsSpan(length).ToArray();
        stream.Sources = stream.Sources.Where(s => s.Offset + s.Length > length)
            .Select(s => new SourcePart(Math.Max(0, s.Offset - length), s.Offset < length ? s.Length + s.Offset - length : s.Length, s.Input)).ToList();
    }

    private void FlushIncomplete(StreamBuffer stream, string reason = "Лог закончился до завершения пакета.")
    {
        if (stream.PendingId != 0) Annotate(stream.PendingId, reason, true, true);
        stream.PendingId = 0; stream.Bytes = []; stream.Sources.Clear();
    }

    private long NewId() => ++nextId;

    private void Put(InspectedPacket packet)
    {
        if (packets.ContainsKey(packet.Id))
            packets[packet.Id] = packet;
        else if (packet.Id == nextId)
        {
            packets.Add(packet.Id, packet);
            packetOrder.Enqueue(packet.Id);
        }
        else return; // An old packet can be referenced by an exchange after leaving the window.
        changedPackets.Add(packet.Id);
        TrimPackets();
    }

    private void Annotate(long id, string message, bool error = false, bool incomplete = false)
    {
        if (!packets.TryGetValue(id, out var packet)) return;
        Put(packet with { Diagnostic = Join(packet.Diagnostic, message), HasError = packet.HasError || error,
            IsIncomplete = packet.IsIncomplete || incomplete });
    }

    private void Link(long id, long related)
    {
        if (!packets.TryGetValue(id, out var packet)) return;
        Put(packet with { RelatedPacketIds = packet.RelatedPacketIds.Append(related).Distinct().ToArray() });
    }
    private static string Join(string first, string second) => string.IsNullOrEmpty(first) ? second : $"{first} {second}";
    private static string Scope(int session, string channel) => $"{session}:{channel}";
    private static string Pair(string a, string b) => string.CompareOrdinal(a, b) < 0 ? $"{a}/{b}" : $"{b}/{a}";
    private static string RequestKey(string scope, CosemOperationKind kind, byte invoke) => $"{scope}|{kind}|{invoke & 15}";
    private static bool IsWrapperStart(ReadOnlySpan<byte> bytes) => bytes is [0, 1, ..];
    private static string LlcDirection(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0xE6 or 0xFF, 0xE6, 0, ..] => "TX",
        [0xE6 or 0xFF, 0xE7, 0, ..] => "RX",
        _ => "?"
    };
    private static string ApduDirection(byte tag) => tag switch
    {
        0x01 or 0x60 or 0x62 or 0xC0 or 0xC1 or 0xC3 or 0x21 or 0xC8 or 0xC9 or 0xCB or 0xD0 or 0xD1 or 0xD3 => "TX",
        0x08 or 0x0F or 0x61 or 0x63 or 0xC4 or 0xC5 or 0xC7 or 0x28 or 0xCC or 0xCD or 0xCF or 0xD4 or 0xD5 or 0xD7 => "RX",
        _ => "?"
    };
    private static bool IsApduStart(byte tag) => ApduDirection(tag) != "?" || tag is 0x25 or 0xDB or 0xDC;
    private static bool HasValidHdlcBody(ReadOnlyMemory<byte> bytes) =>
        new HdlcCodec { AllowMissingClosingFlag = true }.Decode(new ReadOnlySequence<byte>(bytes)).Status == DecodeStatus.Done;

    private static int VerifyHdlcLength(byte[] bytes, int declared)
    {
        int observed = bytes.Length - 2;
        if (observed == declared || observed is < 7 or > 0x7FF || bytes[^1] != 0x7E) return declared;

        // Only blame the length if changing that field alone restores both the boundary and the checksums.
        var candidate = bytes.AsSpan(0, bytes.Length - 1).ToArray();
        candidate[1] = (byte)((candidate[1] & 0xF8) | (observed >> 8));
        candidate[2] = (byte)observed;
        return HasValidHdlcBody(candidate) ? observed : declared;
    }

    private static int FindValidFrameStart(ReadOnlyMemory<byte> bytes, bool includeWrapper)
    {
        for (int i = 1; i < bytes.Length - 3; i++)
            if (IsValidFrameStart(bytes[i..], includeWrapper)) return i;
        return -1;
    }
    private static bool IsValidFrameStart(ReadOnlyMemory<byte> bytes, bool includeWrapper)
    {
        var data = bytes.Span;
        if (data.Length >= 9 && data[0] == 0x7E && (data[1] & 0xF0) == 0xA0)
        {
            int length = ((data[1] & 7) << 8) | data[2];
            return length >= 7 && length + 2 <= data.Length && data[length + 1] == 0x7E &&
                new HdlcCodec().Decode(new ReadOnlySequence<byte>(bytes[..(length + 2)])).Status == DecodeStatus.Done;
        }
        if (!includeWrapper || data.Length <= 8 || !IsWrapperStart(data) || !IsApduStart(data[8])) return false;
        int payloadLength = BinaryPrimitives.ReadUInt16BigEndian(data[6..]);
        if (payloadLength == 0 || payloadLength > data.Length - 8) return false;
        var decoded = new ApduCodec().Decode(new ReadOnlySequence<byte>(bytes.Slice(8, payloadLength)));
        return decoded.Status == DecodeStatus.Done && decoded.Consumed == payloadLength;
    }
    private static ushort ReadCrc(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset));
    private static string ControlName(byte control) => (control & 0xEF) switch
    {
        0x83 => "SNRM", 0x63 => "UA", 0x43 => "DISC", 0x0F => "DM", 0x87 => "FRMR",
        _ when (control & 1) == 0 => $"I · N(S)={(control >> 1) & 7} · N(R)={(control >> 5) & 7}",
        _ when (control & 0x0F) == 1 => $"RR · N(R)={(control >> 5) & 7}", _ => $"0x{control:X2}"
    };

    private static string? ReadAddress(byte[] bytes, ref int position, int end, bool atFieldBoundary, string name, List<InspectionField> fields)
    {
        int start = position;
        uint value = 0;
        while (position < end && position - start < 4)
        {
            byte current = bytes[position++];
            value = value << 7 | (uint)(current >> 1);
            if ((current & 1) == 0) continue;

            int length = position - start;
            string key = length switch
            {
                2 => $"{value >> 7}.{value & 127}",
                4 => $"{value >> 14}.{value & 16383}",
                _ => value.ToString(CultureInfo.InvariantCulture)
            };
            fields.Add(InspectionField.At(name,
                $"{value} / {length} байт{(length is 2 or 4 ? $" · logical/physical {key}" : "")}", start, length)
                with { IsError = length == 3 });
            return key;
        }
        if (position > start)
            fields.Add(InspectionField.At(name, $"Неполный адрес · {Convert.ToHexString(bytes.AsSpan(start, position - start))}",
                start, position - start) with { IsError = atFieldBoundary || position - start == 4 });
        return null;
    }

    private InspectedPacket InspectNegotiation(InspectedPacket packet, string scope, string source, HdlcFrame frame)
    {
        if (!pendingSnrm.TryGetValue(scope, out var request) || request.Source == source)
            return packet with { Diagnostic = "Нет соответствующего SNRM. Итоговые лимиты неизвестны." };

        Link(request.Id, packet.Id);
        packet = packet with { RelatedPacketIds = [request.Id] };
        try
        {
            var result = HdlcNegotiation.Negotiate(request.Proposal, frame.Information);
            if (packets.TryGetValue(request.Id, out var snrm))
                Put(snrm with { NegotiatedLink = result.Effective });
            return packet with { NegotiatedLink = result.Effective };
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentOutOfRangeException)
        {
            return packet with { HasError = true, Diagnostic = $"Невозможно согласовать параметры HDLC. {error.Message}" };
        }
    }

    private InspectedPacket RememberProposal(InspectedPacket packet, string scope, string source)
    {
        var group = packet.Fields.FirstOrDefault(field => field.Name == InspectionField.HdlcParametersName);
        if (group is null)
        {
            pendingSnrm[scope] = (packet.Id, source, null);
            return packet;
        }
        if (group.IsError)
            return packet with { HasError = true, Diagnostic = "Некорректная группа параметров SNRM." };
        var defaults = new HdlcLinkParameters();
        int Value(string name, int fallback)
        {
            var field = group.Children.FirstOrDefault(item => item.Name == name);
            return field is null || field.Value == "0" ? fallback : int.Parse(field.Value, CultureInfo.InvariantCulture);
        }

        var proposal = new HdlcLinkParameters(
            Value("maxTx", defaults.MaximumTransmitInformationBytes), Value("maxRx", defaults.MaximumReceiveInformationBytes),
            Value("windowTx", defaults.TransmitWindowFrames), Value("windowRx", defaults.ReceiveWindowFrames));
        pendingSnrm[scope] = (packet.Id, source, proposal);
        return packet;
    }

    private static InspectionField ReadUaParameters(byte[] bytes, int start, int length)
    {
        var children = new List<InspectionField>();
        bool invalid = length < 3 || bytes[start] != 0x81 || bytes[start + 1] != 0x80 || bytes[start + 2] != length - 3;
        if (length >= 3 && bytes[start] == 0x81 && bytes[start + 1] == 0x80)
        {
            int position = start + 3;
            while (position + 2 <= start + length)
            {
                int fieldStart = position;
                byte tag = bytes[position++];
                int size = bytes[position++];
                if (size is < 1 or > 4 || size > start + length - position)
                {
                    invalid = true;
                    break;
                }
                uint value = 0;
                for (int i = 0; i < size; i++) value = value << 8 | bytes[position++];
                string name = tag switch { 5 => "maxTx", 6 => "maxRx", 7 => "windowTx", 8 => "windowRx", _ => $"Parameter {tag:X2}" };
                invalid |= children.Any(field => field.Name == name) || tag switch
                {
                    5 or 6 => size > 2 || value > HdlcNegotiation.MaximumInformationBytes,
                    7 or 8 => size != 4 || value > 7,
                    _ => true
                };
                children.Add(InspectionField.At(name, value.ToString(CultureInfo.InvariantCulture), fieldStart, size + 2));
            }
            invalid |= position != start + length;
        }
        return InspectionField.At(InspectionField.HdlcParametersName, $"{length} байт", start, length, children.ToArray())
            with { IsError = invalid };
    }
}
