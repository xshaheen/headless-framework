// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Checks;
using Headless.MultiTenancy;

namespace Headless.Permissions;

internal sealed class GrantPermissionsSeedHelper(
    IPermissionDefinitionManager permissionDefinitionManager,
    IPermissionGrantStore permissionGrantStore,
    ICurrentTenant currentTenant
) : IGrantPermissionsSeedHelper
{
    private const int _MaxSaveAttempts = 3;

    public async ValueTask GrantAllPermissionsToRoleAsync(
        string roleName,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrWhiteSpace(roleName);
        Argument.IsPortableKey(roleName);

        if (tenantId is not null)
        {
            // An empty tenant would store rows no tenant reads, because only null means the host, and would share
            // the host's cache scope ("t:").
            Argument.IsNotNullOrWhiteSpace(tenantId);
            Argument.IsPortableKey(tenantId);
        }

        using var tenantScope = tenantId is not null ? currentTenant.Change(tenantId) : null;

        var allPermissionNames = await _GetAllPermissionNamesAsync(cancellationToken).ConfigureAwait(false);

        if (allPermissionNames.Length == 0)
        {
            return;
        }

        for (var attempt = 1; ; attempt++)
        {
            var current = await permissionGrantStore
                .GetVersionedAsync(
                    allPermissionNames,
                    RolePermissionGrantProvider.ProviderName,
                    roleName,
                    cancellationToken
                )
                .ConfigureAwait(false);

            var wanted = new Dictionary<string, bool?>(current.Grants.Count, StringComparer.Ordinal);

            foreach (var (name, isGranted) in current.Grants)
            {
                wanted[name] = isGranted ?? true;
            }

            try
            {
                _ = await permissionGrantStore
                    .SetVersionedAsync(
                        wanted,
                        RolePermissionGrantProvider.ProviderName,
                        roleName,
                        current.Version,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                return;
            }
            catch (DBConcurrencyException)
                when (attempt < _MaxSaveAttempts && !cancellationToken.IsCancellationRequested)
            {
                // Another host seeded or updated the same role concurrently; re-read its version and keep its records.
            }
        }
    }

    private async Task<string[]> _GetAllPermissionNamesAsync(CancellationToken cancellationToken = default)
    {
        var permissions = await permissionDefinitionManager
            .GetPermissionsAsync(cancellationToken)
            .ConfigureAwait(false);

        var permissionNames = permissions
            .Where(p =>
                p.Providers.Count == 0
                || p.Providers.Contains(RolePermissionGrantProvider.ProviderName, StringComparer.Ordinal)
            )
            .Select(p => p.Name)
            .ToArray();

        return permissionNames;
    }
}

/// <summary>
/// Seed-time helper for granting permissions during data initialization. Intended for use inside
/// data seeders or hosted startup services, not in the application request path.
/// </summary>
public interface IGrantPermissionsSeedHelper
{
    /// <summary>
    /// Grants every currently-defined permission that allows the <c>Role</c> provider to the given role,
    /// leaving any permission that already has a grant or denial record untouched (idempotent), and refreshes the
    /// role's cached grant statuses. Runs under <paramref name="tenantId"/> when provided; otherwise runs under the
    /// ambient tenant. A caller inside a tenant scope that wants to seed the host role calls this inside
    /// <c>currentTenant.Change(null)</c>.
    /// </summary>
    /// <param name="roleName">Name of the role to receive the grants.</param>
    /// <param name="tenantId">
    /// Optional tenant to scope the grants; uses the ambient tenant when <see langword="null"/>. To seed the host role
    /// from inside a tenant scope, switch with <c>currentTenant.Change(null)</c> before calling.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="roleName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="roleName"/> is empty or white space, <paramref name="tenantId"/> is empty or white space, or
    /// either is text some provider would not keep unchanged as a key.
    /// </exception>
    /// <exception cref="DBConcurrencyException">Concurrent writes changed the role's grants across all retry attempts.</exception>
    ValueTask GrantAllPermissionsToRoleAsync(
        string roleName,
        string? tenantId = null,
        CancellationToken cancellationToken = default
    );
}
