namespace EMCLDesktop.Services.PacketInspection;

internal sealed record ParsedLog(IReadOnlyList<InspectedPacket> Packets, int IgnoredLines, long TotalPackets)
{
    internal static ParsedLog Parse(string text, int limit, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var packets = PacketAnalyzer.AnalyzeText(text, out int ignored, out long total, token, limit);
        return new(packets, ignored, total);
    }

    // The analyzer publishes both the original frames and the composite. Keep one logical
    // response and its original frames, including GET-next requests, for the byte view.
    internal IReadOnlyList<ComparisonPacket> LogicalPackets(CancellationToken token)
    {
        var byId = Packets.ToDictionary(p => p.Id);
        var consumed = new HashSet<long>();
        var result = new List<ComparisonPacket>(Packets.Count);
        var continuations = Packets.Where(p => p.IsBlockContinuation)
            .SelectMany(p => p.RelatedPacketIds.Select(id => (id, packet: p)))
            .ToLookup(item => item.id, item => item.packet);

        foreach (var packet in Packets.Reverse())
        {
            token.ThrowIfCancellationRequested();
            if (consumed.Contains(packet.Id)) continue;
            if (packet.AssemblySourcePacketIds.Count == 0)
            {
                result.Add(new(packet, packet.Bytes, packet.Id));
                continue;
            }

            var frames = new List<InspectedPacket>();
            var requests = new HashSet<long>();
            CollectFrames(packet);
            if (frames.Count == 0) continue;
            frames.Sort((left, right) => left.Id.CompareTo(right.Id));
            var bytes = new byte[frames.Sum(p => p.Bytes.Length)];
            int offset = 0;
            foreach (var frame in frames)
            {
                frame.Bytes.CopyTo(bytes, offset);
                offset += frame.Bytes.Length;
            }
            result.Add(new(packet, bytes, frames[0].Id) { SourceFrames = frames });

            void CollectFrames(InspectedPacket part)
            {
                if (!consumed.Add(part.Id)) return;
                if (part.AssemblySourcePacketIds.Count == 0)
                {
                    frames.Add(part);
                    return;
                }

                foreach (long id in part.AssemblySourcePacketIds)
                {
                    if (!byId.TryGetValue(id, out var source)) continue;
                    CollectFrames(source);
                    if (part.Framing != InspectedPacket.AssembledValueFraming) continue;
                    foreach (long request in source.RelatedPacketIds)
                        if (requests.Add(request))
                            foreach (var next in continuations[request])
                                if (next.Id < part.Id) CollectFrames(next);
                }
            }
        }
        result.Sort((left, right) => left.FirstFrameId.CompareTo(right.FirstFrameId));
        return result;
    }
}

internal readonly record struct PacketKey(string Kind, string Direction, InspectionTarget? Target);

internal sealed record ComparisonPacket(InspectedPacket Packet, byte[] Bytes, long FirstFrameId)
{
    internal IReadOnlyList<InspectedPacket>? SourceFrames { get; init; }

    internal InspectedPacket ForInspection()
    {
        if (SourceFrames is null) return Packet;

        // A logical response may include GET-next requests between its data blocks. The
        // analyzer's ranges refer to the assembled data frames, so translate them to the
        // offsets of the original exchange shown in the comparison.
        var offsets = new int[Packet.Bytes.Length];
        var fields = new List<InspectionField>();
        int wireOffset = 0, assembledOffset = 0;
        foreach (var frame in SourceFrames)
        {
            int start = wireOffset;
            wireOffset += frame.Bytes.Length;
            if (!frame.IsBlockContinuation)
                for (int i = start; i < wireOffset && assembledOffset < offsets.Length; i++)
                    offsets[assembledOffset++] = i;
            var children = frame.Fields.Select(field => Remap(field, range =>
                [new InspectionRange(start + range.Offset, range.Length)])).ToArray();
            fields.Add(InspectionField.At($"Кадр № {frame.Id}", frame.Kind, start, frame.Bytes.Length, children));
        }
        var mapped = new MappedPayload(Packet.Bytes, offsets);
        foreach (var field in Packet.Fields.Where(field => field.Name != InspectedPacket.AssemblySourcesFieldName))
            fields.Add(Remap(field, range => mapped.Ranges(range.Offset, range.Length)));
        return Packet with { Bytes = Bytes, Fields = fields };

        static InspectionField Remap(InspectionField field, Func<InspectionRange, IReadOnlyList<InspectionRange>> map) =>
            field with
            {
                Ranges = field.Ranges.SelectMany(map).ToArray(),
                Children = field.Children.Select(child => Remap(child, map)).ToArray()
            };
    }

    internal PacketKey Key => new(Packet.Framing == InspectedPacket.AssembledValueFraming
        ? "GET response" : Packet.Kind, Packet.Direction, Packet.Target);
}

internal sealed record PacketPair(ComparisonPacket? Left, ComparisonPacket? Right, bool Ambiguous = false)
{
    internal bool IsPaired => Left is not null && Right is not null && !Ambiguous;
    internal bool BytesMatch => IsPaired && Left!.Bytes.AsSpan().SequenceEqual(Right!.Bytes);
    internal bool CanCompareFields => IsPaired && HasFields(Left!.Packet) && HasFields(Right!.Packet);

    private static bool HasFields(InspectedPacket packet) => !packet.IsIncomplete &&
        (packet.DataValue is not null || packet.ResultCode is not null || packet.Target is not null && !packet.HasError ||
         PacketFieldDetails.HasProtocolFields(packet));
}

internal sealed record LogComparison(ParsedLog Left, ParsedLog Right, IReadOnlyList<PacketPair> Pairs,
    IReadOnlyList<ComparisonPacket> LeftPackets, IReadOnlyList<ComparisonPacket> RightPackets)
{
    internal static LogComparison Compare(ParsedLog left, ParsedLog right, CancellationToken token = default)
    {
        var first = left.LogicalPackets(token);
        var second = right.LogicalPackets(token);
        return new(left, right, MatchPackets(first, second, token), first, second);
    }

    internal static IReadOnlyList<PacketPair> MatchPackets(IReadOnlyList<ComparisonPacket> first,
        IReadOnlyList<ComparisonPacket> second, CancellationToken token)
    {
        var pairs = new List<PacketPair>(Math.Max(first.Count, second.Count));

        // Match equal-frequency keys in occurrence order. Reject crossings, then repeat
        // inside the resulting gaps, where the surrounding anchors disambiguate repeats.
        Align(0, first.Count, 0, second.Count, true);
        return pairs;

        void Align(int leftStart, int leftEnd, int rightStart, int rightEnd, bool split)
        {
            var leftIndices = Index(first, leftStart, leftEnd);
            var rightIndices = Index(second, rightStart, rightEnd);
            var matches = new int[leftEnd - leftStart];
            Array.Fill(matches, -1);

            foreach (var (key, indices) in leftIndices)
            {
                if (!rightIndices.TryGetValue(key, out var others) || indices.Count != others.Count) continue;
                for (int i = 0; i < indices.Count; i++)
                    matches[indices[i] - leftStart] = others[i];
            }

            int last = rightStart - 1;
            var ordered = new bool[matches.Length];
            for (int i = 0; i < matches.Length; i++)
            {
                ordered[i] = matches[i] > last;
                last = Math.Max(last, matches[i]);
            }
            int next = rightEnd;
            for (int i = matches.Length - 1; i >= 0; i--)
            {
                if (matches[i] < 0) continue;
                ordered[i] &= matches[i] < next;
                next = Math.Min(next, matches[i]);
            }

            int a = leftStart, b = rightStart;
            for (int i = 0; i < matches.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (!ordered[i]) continue;
                Gap(leftStart + i, matches[i]);
                var firstPacket = first[a++];
                var secondPacket = second[b++];
                pairs.Add(new(firstPacket, secondPacket, firstPacket.Packet.HasAmbiguousRequest || secondPacket.Packet.HasAmbiguousRequest));
            }
            Gap(leftEnd, rightEnd);

            void Gap(int endA, int endB)
            {
                if (split && a < endA && b < endB)
                {
                    Align(a, endA, b, endB, false);
                    a = endA;
                    b = endB;
                    return;
                }

                while (a < endA)
                {
                    var packet = first[a++];
                    pairs.Add(new(packet, null, rightIndices.ContainsKey(packet.Key) || packet.Packet.HasAmbiguousRequest));
                }
                while (b < endB)
                {
                    var packet = second[b++];
                    pairs.Add(new(null, packet, leftIndices.ContainsKey(packet.Key) || packet.Packet.HasAmbiguousRequest));
                }
            }
        }

        Dictionary<PacketKey, List<int>> Index(IReadOnlyList<ComparisonPacket> packets, int start, int end)
        {
            var indices = new Dictionary<PacketKey, List<int>>();
            for (int i = start; i < end; i++)
            {
                token.ThrowIfCancellationRequested();
                var key = packets[i].Key;
                if (!indices.TryGetValue(key, out var list)) indices.Add(key, list = []);
                list.Add(i);
            }
            return indices;
        }
    }
}
