namespace EMCLDesktop.Services.PacketInspection;

internal sealed class PacketSearch
{
    private readonly string query;
    private readonly string? hex;

    internal PacketSearch(string query)
    {
        this.query = query;
        string compact = string.Concat(query.Where(c => !char.IsWhiteSpace(c)));
        if (compact.Length >= 2 && compact.Length % 2 == 0 && compact.All(Uri.IsHexDigit))
            hex = compact;
    }

    internal bool Contains(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);

    internal bool Matches(InspectedPacket packet, byte[] bytes) =>
        Contains(packet.Details) || Contains(packet.ValueText) || Contains(packet.Origin) ||
        packet.Fields.Any(MatchesField) ||
        hex is not null && Convert.ToHexString(bytes).Contains(hex, StringComparison.OrdinalIgnoreCase);

    private bool MatchesField(InspectionField field) =>
        Contains(field.Name) || Contains(field.Value) || field.Children.Any(MatchesField);
}
