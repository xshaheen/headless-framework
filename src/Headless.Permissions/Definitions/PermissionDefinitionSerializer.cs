// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Headless.Serializer;
using Microsoft.Extensions.Options;

namespace Headless.Permissions;

/// <summary>
/// Default implementation of <see cref="IPermissionDefinitionSerializer"/>. Serializing refuses a name, display
/// name, or joined provider list longer than the column <see cref="PermissionsStorageOptions"/> configures for it, so
/// an over-long definition fails here with the offending value instead of at the database.
/// </summary>
internal sealed class PermissionDefinitionSerializer(
    IGuidGenerator guidGenerator,
    IOptions<PermissionsStorageOptions> storageOptions
) : IPermissionDefinitionSerializer
{
    private readonly PermissionsStorageOptions _lengths = storageOptions.Value;

    public (
        IReadOnlyCollection<PermissionGroupDefinitionRecord>,
        IReadOnlyCollection<PermissionDefinitionRecord>
    ) Serialize(IEnumerable<PermissionGroupDefinition> groups)
    {
        var permissionGroupRecords = new List<PermissionGroupDefinitionRecord>();
        var permissionRecords = new List<PermissionDefinitionRecord>();

        foreach (var permissionGroup in groups)
        {
            permissionGroupRecords.Add(Serialize(permissionGroup));
            permissionRecords.AddRange(
                permissionGroup.GetFlatPermissions().Select(permission => Serialize(permission, permissionGroup))
            );
        }

        return (permissionGroupRecords.ToArray(), permissionRecords.ToArray());
    }

    public PermissionGroupDefinitionRecord Serialize(PermissionGroupDefinition group)
    {
        Argument.IsLessThanOrEqualTo(group.Name.Length, _lengths.PermissionGroupDefinitionsNameMaxLength);
        Argument.IsLessThanOrEqualTo(group.DisplayName.Length, _lengths.PermissionGroupDefinitionsDisplayNameMaxLength);

        using (CultureHelper.Use(CultureInfo.InvariantCulture))
        {
            var permissionGroupRecord = new PermissionGroupDefinitionRecord(
                guidGenerator.Create(),
                group.Name,
                group.DisplayName
            );

            // The record is compared with the stored one to decide whether the store is current, so its bag holds what
            // the store reads back (a long for an int, a name for an enum), not the values the code declared.
            foreach (var property in JsonConstants.DefaultStorageJsonOptions.RoundTrip(group.ExtraProperties) ?? [])
            {
                permissionGroupRecord.SetProperty(property.Key, property.Value);
            }

            return permissionGroupRecord;
        }
    }

    public PermissionDefinitionRecord Serialize(PermissionDefinition permission, PermissionGroupDefinition group)
    {
        Argument.IsLessThanOrEqualTo(group.Name.Length, _lengths.PermissionGroupDefinitionsNameMaxLength);
        Argument.IsLessThanOrEqualTo(permission.Name.Length, _lengths.PermissionDefinitionsNameMaxLength);
        Argument.IsLessThanOrEqualTo(permission.DisplayName.Length, _lengths.PermissionDefinitionsDisplayNameMaxLength);

        if (permission.Parent is { } parent)
        {
            Argument.IsLessThanOrEqualTo(parent.Name.Length, _lengths.PermissionDefinitionsNameMaxLength);
        }

        var providers = _SerializeProviders(permission.Providers, permission.Name);

        if (providers is not null)
        {
            Argument.IsLessThanOrEqualTo(providers.Length, _lengths.PermissionDefinitionsProvidersMaxLength);
        }

        using (CultureHelper.Use(CultureInfo.InvariantCulture))
        {
            var permissionRecord = new PermissionDefinitionRecord(
                guidGenerator.Create(),
                group.Name,
                permission.Name,
                permission.Parent?.Name,
                permission.DisplayName,
                permission.IsEnabled,
                providers,
                permission.IsSecurityCritical,
                SerializeDependsOn(permission.DependsOn)
            );

            // The record is compared with the stored one to decide whether the store is current, so its bag holds what
            // the store reads back (a long for an int, a name for an enum), not the values the code declared.
            foreach (
                var property in JsonConstants.DefaultStorageJsonOptions.RoundTrip(permission.ExtraProperties) ?? []
            )
            {
                permissionRecord.SetProperty(property.Key, property.Value);
            }

            return permissionRecord;
        }
    }

    private static string? _SerializeProviders(List<string> providers, string permissionName)
    {
        if (providers.Count == 0)
        {
            return null;
        }

        foreach (var provider in providers)
        {
            Argument.IsNotNullOrWhiteSpace(
                provider,
                message: $"Permission '{permissionName}' declares a blank provider name.",
                paramName: nameof(providers)
            );
            Argument.IsTrue(
                !provider.Contains(',', StringComparison.Ordinal),
                $"Provider name '{provider}' on permission '{permissionName}' cannot contain ','.",
                paramName: nameof(providers)
            );
        }

        return providers.JoinAsString(',');
    }

    internal static string? SerializeDependsOn(IReadOnlyList<string> dependsOn)
    {
        return dependsOn.Count != 0
            ? JsonSerializer.Serialize(dependsOn, JsonConstants.DefaultStorageJsonOptions)
            : null;
    }

    internal static string[] DeserializeDependsOn(string? dependsOn)
    {
        if (dependsOn.IsNullOrWhiteSpace())
        {
            return [];
        }

        return JsonSerializer.Deserialize<string[]>(dependsOn, JsonConstants.DefaultStorageJsonOptions) ?? [];
    }
}

/// <summary>
/// Converts in-memory permission definitions into their database record equivalents so they can be
/// persisted by <see cref="IPermissionDefinitionRecordRepository"/>.
/// </summary>
public interface IPermissionDefinitionSerializer
{
    /// <summary>
    /// Serializes a collection of permission groups and all their flattened child permissions into
    /// parallel record lists ready for batch persistence. Each record receives a new <see cref="Guid"/>
    /// id from <c>IGuidGenerator</c>.
    /// </summary>
    (IReadOnlyCollection<PermissionGroupDefinitionRecord>, IReadOnlyCollection<PermissionDefinitionRecord>) Serialize(
        IEnumerable<PermissionGroupDefinition> groups
    );

    /// <summary>Serializes a single permission group definition into a database record.</summary>
    PermissionGroupDefinitionRecord Serialize(PermissionGroupDefinition group);

    /// <summary>
    /// Serializes a single permission definition into a database record. The owning
    /// <paramref name="group"/> is required to populate <see cref="PermissionDefinitionRecord.GroupName"/>.
    /// The permission's <see cref="PermissionDefinition.Providers"/> list is stored as a comma-joined string, and
    /// <see cref="PermissionDefinition.DependsOn"/> is stored as a JSON array string.
    /// </summary>
    /// <param name="permission">The permission definition to serialize.</param>
    /// <param name="group">The group that owns this permission; used to set <c>GroupName</c> on the record.</param>
    PermissionDefinitionRecord Serialize(PermissionDefinition permission, PermissionGroupDefinition group);
}
