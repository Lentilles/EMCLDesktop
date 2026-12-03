using System.Collections.Immutable;
using EMCL.Client.Sessions;
using EMCL.Core.Access;
using EMCL.Core.Codecs;
using EMCL.Core.Objects;
using EMCL.Core.Values;
using EMCL.Objects.Association;
using EMCL.Objects.Catalog;

namespace EMCLDesktop.Services;

internal static class AssociationCatalogReader
{
    private const int AccessRightsField = 3;
    private const int ObjectEntryFieldCount = 4;

    public static async Task<(ImportedAssociation Association, int Skipped, ImmutableDictionary<LogicalName, string> Errors)> ImportAsync(
        AssociationObjectStream stream, byte version, bool ignoreDuplicates, ProtocolLimits limits,
        IProgress<ObjectListProgress>? progress, CancellationToken cancellationToken)
    {
        int total = stream.TotalCount;
        progress?.Report(new ObjectListProgress(0, total));
        var entries = new List<AssociationObjectEntry>();
        await foreach (var entry in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            entries.Add(entry);
            progress?.Report(new ObjectListProgress(stream.CurrentCount, total));
        }

        // Apply catalog validation after the complete GET has been checked by EMCL.
        var catalog = new ObjectCatalog("meter");
        var rights = ImmutableDictionary.CreateBuilder<LogicalName, ObjectAccessRights>();
        var errors = ImmutableDictionary.CreateBuilder<LogicalName, string>();
        var duplicates = ignoreDuplicates ? new IdenticalObjectListDuplicateFilter(limits) : null;
        int skipped = 0;
        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (duplicates?.IsDuplicate(entry) == true)
            {
                skipped++;
                continue;
            }

            try
            {
                catalog.Add(new CosemObject(entry.Descriptor, entry.LogicalName));
            }
            catch (ArgumentException error)
            {
                throw new AssociationImportException($"Invalid object_list: {error.Message}", error);
            }
            rights.Add(entry.LogicalName, entry.Rights);
            if (!entry.Diagnostics.IsDefaultOrEmpty)
            {
                var messages = entry.Diagnostics.Select(diagnostic => DescribeDiagnostic(entry.RawValue, diagnostic));
                errors.Add(entry.LogicalName, $"Ошибка в object_list. {string.Join('\n', messages)}");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var association = new ImportedAssociation(catalog, new("current", version, rights.ToImmutable()));
        return (association, skipped, errors.ToImmutable());
    }

    private static string DescribeDiagnostic(DlmsValue entry, AssociationObjectEntryDiagnostic diagnostic) =>
        diagnostic.Kind switch
        {
            AssociationObjectEntryDiagnosticKind.ObjectStructure =>
                $"Запись объекта: {StructureError(entry, ObjectEntryFieldCount) ?? diagnostic.Message}",
            AssociationObjectEntryDiagnosticKind.AccessRights =>
                $"access_rights: {StructureError(entry.Items[AccessRightsField], 2) ?? diagnostic.Message}",
            AssociationObjectEntryDiagnosticKind.AttributeAccess =>
                DescribeAccessListError(entry.Items[AccessRightsField].Items[0], "attribute_access", 3, diagnostic.Message),
            AssociationObjectEntryDiagnosticKind.MethodAccess =>
                DescribeAccessListError(entry.Items[AccessRightsField].Items[1], "method_access", 2, diagnostic.Message),
            _ => diagnostic.Message
        };

    private static string DescribeAccessListError(DlmsValue list, string path, int expectedFields, string message)
    {
        if (list.Type != DlmsType.Array)
            return $"{path}: ожидался массив, получено {list.Type}.";

        for (int index = 0; index < list.Items.Length; index++)
        {
            if (StructureError(list.Items[index], expectedFields) is { } error)
                return $"{path}, запись {index + 1}: {error}";
        }
        return $"{path}: {message}";
    }

    private static string? StructureError(DlmsValue value, int expectedFields)
    {
        if (value.Type != DlmsType.Structure)
            return $"ожидалась структура, получено {value.Type}.";
        return value.Items.Length == expectedFields ? null :
            $"ожидалось полей: {expectedFields}, получено: {value.Items.Length}.";
    }

}
