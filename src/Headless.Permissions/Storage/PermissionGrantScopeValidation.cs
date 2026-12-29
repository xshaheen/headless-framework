// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Permissions;

/// <summary>Shared scope and record key checks for relational and EF Core permission grant repositories.</summary>
internal static class PermissionGrantScopeValidation
{
    public static void ValidateName(string name)
    {
        Argument.IsNotNull(name);
        Argument.IsPortableKey(name);
    }

    public static void ValidateNames(IReadOnlyCollection<string> names)
    {
        Argument.IsNotNull(names);

        foreach (var name in names)
        {
            Argument.IsNotNull(name, paramName: nameof(names));
            Argument.IsPortableKey(name, paramName: nameof(names));
        }
    }

    public static string? ValidateTenantId(string? tenantId)
    {
        return Argument.IsPortableKey(tenantId);
    }

    public static string? ValidateReadScope(string providerName, string providerKey, string? tenantId)
    {
        Argument.IsPortableKey(providerName);
        Argument.IsPortableKey(providerKey);

        return ValidateTenantId(tenantId);
    }

    public static string? ValidateProviderKeysScope(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        string? tenantId
    )
    {
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKeys);

        foreach (var providerKey in providerKeys)
        {
            Argument.IsNotNullOrEmpty(providerKey, paramName: nameof(providerKeys));
            Argument.IsPortableKey(providerKey, paramName: nameof(providerKeys));
        }

        return ValidateTenantId(tenantId);
    }

    public static string? ValidateNamesAndProviderKeysScope(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        string? tenantId
    )
    {
        Argument.IsPortableKey(providerName);
        Argument.IsNotNull(providerKeys);
        var validatedTenant = ValidateTenantId(tenantId);

        foreach (var providerKey in providerKeys)
        {
            Argument.IsPortableKey(providerKey, paramName: nameof(providerKeys));
        }

        return validatedTenant;
    }

    public static string? ValidatePrefixScope(string providerName, string providerKeyPrefix, string? tenantId)
    {
        Argument.IsPortableKey(providerName);
        Argument.IsNotNullOrWhiteSpace(providerKeyPrefix);
        Argument.IsPortableKey(providerKeyPrefix);

        return ValidateTenantId(tenantId);
    }

    public static List<PermissionGrantRecord> Materialize(
        IEnumerable<PermissionGrantRecord> permissionGrants,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var records = permissionGrants.TryGetNonEnumeratedCount(out var count)
            ? new List<PermissionGrantRecord>(count)
            : [];

        foreach (var permissionGrant in permissionGrants)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Argument.IsPortableKey(permissionGrant.Name);
            Argument.IsPortableKey(permissionGrant.ProviderName);
            Argument.IsPortableKey(permissionGrant.ProviderKey);
            Argument.IsPortableKey(permissionGrant.TenantId);
            records.Add(permissionGrant);
        }

        return records;
    }
}
