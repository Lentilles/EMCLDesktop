using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using EMCL.Core.Access;
using EMCL.Core.Objects;
using EMCLDesktop.ViewModels;

namespace EMCLDesktop.Services;

internal static class SavedConfiguration
{
    public const string Format = "EMCLDesktop";
    public const string LegacyFormat = "EMCLDirector";
    public const int Version = 1;
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true
    };

    public static SavedCatalog CaptureCatalog(IEnumerable<MeterObjectViewModel> objects,
        SavedCatalogAssociation? association = null) =>
        new(objects.Select(obj =>
        {
            var attributes = obj.Attributes.Select(attribute => new SavedAttribute(attribute.Index, attribute.Name,
                attribute.Type, attribute.HasDeclaredType, attribute.Access, attribute.CanRead,
                attribute.Value, attribute.RawAccessMode)).ToArray();
            var methods = obj.Methods.Select(method => new SavedMethod(method.Index, method.Name,
                method.ParameterType, method.Access)).ToArray();
            return new SavedObject(obj.Obis, obj.ClassId, obj.ClassVersion, obj.ClassName,
                attributes, methods, obj.ObjectListError, obj.IsCustom);
        }).ToArray(), association);

    public static ImmutableDictionary<LogicalName, SavedObjectAccess> CaptureAttributeAccess(
        IEnumerable<MeterObjectViewModel> objects, byte associationVersion) =>
        objects.Where(obj => !obj.IsCustom).ToImmutableDictionary(obj => obj.LogicalName, obj =>
            new SavedObjectAccess(obj.ClassId, obj.Attributes.Select(attribute =>
                    attribute.RawAccessMode is byte mode ? new AttributeAccess(attribute.Index, mode, [])
                        : ParseLegacyAccess(attribute, associationVersion))
                .OfType<AttributeAccess>().ToImmutableArray()));

    private static AttributeAccess? ParseLegacyAccess(AttributeViewModel attribute, byte version)
    {
        // Older configurations stored the display text, including the numeric mode.
        string text = attribute.Access.Split(';', 2)[0];
        string marker = version == 1 ? " (код " : " (0x";
        int markerIndex = text.LastIndexOf(marker, StringComparison.Ordinal);
        if (markerIndex < 0 || !text.EndsWith(')')) return null;
        var number = text.AsSpan()[(markerIndex + marker.Length)..^1];
        if (!byte.TryParse(number, version == 1 ? NumberStyles.None : NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out byte mode)) return null;
        var access = new AttributeAccess(attribute.Index, mode, []);
        return text == DlmsDisplay.AttributeAccess(access, version) ? access : null;
    }

    public static MeterObjectViewModel[] RestoreCatalog(SavedCatalog catalog, bool forceCustom = false)
    {
        if (catalog.Objects is null)
            throw new FormatException("В сохранённом каталоге отсутствует список объектов.");
        var objects = new List<MeterObjectViewModel>(catalog.Objects.Length);
        var seen = new HashSet<LogicalName>();
        foreach (var saved in catalog.Objects)
        {
            if (saved is null || saved.Obis is null || saved.Attributes is null || saved.Methods is null)
                throw new FormatException("В сохранённом каталоге есть неполный объект.");
            var logicalName = LogicalName.Parse(saved.Obis);
            if (!seen.Add(logicalName))
                throw new FormatException($"Повторяющийся OBIS в каталоге: {saved.Obis}.");
            var definition = saved.ClassName is null or MeterObjectViewModel.UnknownClassName
                ? CatalogDefinitions.Find(saved.ClassId, saved.ClassVersion)
                : null;
            var obj = new MeterObjectViewModel(logicalName, saved.ClassId,
                saved.ClassVersion, definition?.Name ?? saved.ClassName)
            {
                ObjectListError = saved.ObjectListError,
                IsCustom = forceCustom || saved.IsCustom
            };
            foreach (var item in saved.Attributes)
            {
                if (item is null)
                    throw new FormatException($"У {saved.Obis} есть пустое описание атрибута.");
                var member = definition?.Attributes.FirstOrDefault(attribute => attribute.Index == item.Index);
                string? name = item.Name is null or AttributeViewModel.UnknownName ? member?.Name ?? item.Name : item.Name;
                string? declaredType = item.HasDeclaredType ? item.Type : null;
                if (item.Type is null or AttributeViewModel.UnspecifiedType)
                    declaredType = member?.Type?.ToString() ?? declaredType;
                string? displayedType = declaredType ?? item.Type;
                var attribute = new AttributeViewModel(item.Index, name,
                    declaredType, item.Access ?? "Не указан", item.CanRead)
                {
                    RawAccessMode = item.RawAccessMode,
                    Type = displayedType ?? AttributeViewModel.UnspecifiedType,
                    WriteType = DlmsTypeText.Parse(displayedType),
                    Value = item.Value ?? "Не считано"
                };
                obj.Attributes.Add(attribute);
            }
            foreach (var item in saved.Methods)
            {
                if (item is null)
                    throw new FormatException($"У {saved.Obis} есть пустое описание метода.");
                var member = definition?.Methods.FirstOrDefault(method => method.Index == item.Index);
                string? name = item.Name is null or MethodViewModel.UnknownName ? member?.Name ?? item.Name : item.Name;
                string? parameterType = item.ParameterType is null or MethodViewModel.UnspecifiedParameterType
                    ? member?.ParameterType?.ToString() ?? item.ParameterType
                    : item.ParameterType;
                obj.Methods.Add(new MethodViewModel(item.Index, name, parameterType, item.Access ?? "Не указан"));
            }
            objects.Add(obj);
        }
        return objects.ToArray();
    }
}

internal sealed record SavedCatalog(SavedObject[] Objects, SavedCatalogAssociation? Association = null);
internal sealed record SavedCatalogAssociation(byte Version, string LogicalName, ushort ClientAddress,
    string Authentication)
{
    public static SavedCatalogAssociation FromOptions(MeterConnectionOptions options) =>
        new(options.AssociationVersion, options.AssociationObis, options.ClientAddress,
            options.HighGmac is null ? options.Authentication.ToString() : "HighGMAC");
}
internal sealed record SavedObjectAccess(ushort ClassId, ImmutableArray<AttributeAccess> Attributes);
internal sealed record SavedObject(string Obis, ushort ClassId, byte ClassVersion, string? ClassName,
    SavedAttribute[] Attributes, SavedMethod[] Methods, string? ObjectListError = null, bool IsCustom = false);
internal sealed record SavedAttribute(sbyte Index, string? Name, string? Type, bool HasDeclaredType,
    string? Access, bool CanRead, string? Value, byte? RawAccessMode = null);
internal sealed record SavedMethod(sbyte Index, string? Name, string? ParameterType, string? Access);
