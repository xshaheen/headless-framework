// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;

namespace Headless.Permissions.Testing;

/// <summary>Always allows for any permission.</summary>
public sealed class AlwaysAllowPermissionManager(IPermissionDefinitionManager definitionManager) : IPermissionManager
{
    public Task<GrantedPermissionResult> GetAsync(
        string permissionName,
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(new GrantedPermissionResult(permissionName, isGranted: true));
    }

    public async Task<IReadOnlyList<GrantedPermissionResult>> GetAllAsync(
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    )
    {
        var definitions = await definitionManager.GetPermissionsAsync(cancellationToken).ConfigureAwait(false);

        return definitions.Select(x => new GrantedPermissionResult(x.Name, isGranted: true)).ToList();
    }

    public Task<IReadOnlyList<GrantedPermissionResult>> GetAllAsync(
        IReadOnlyCollection<string> permissionNames,
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult<IReadOnlyList<GrantedPermissionResult>>(
            permissionNames.Select(x => new GrantedPermissionResult(x, isGranted: true)).ToList()
        );
    }

    public Task SetAsync(
        string permissionName,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task SetAsync(
        IReadOnlyCollection<string> permissionNames,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task UnsetAsync(
        string permissionName,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task UnsetAsync(
        IReadOnlyCollection<string> permissionNames,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string providerName, string providerKey, CancellationToken cancellationToken = default)
    {
        return Task.CompletedTask;
    }

    public Task DeleteAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task DeleteByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    /// <summary>Reports every requested permission granted, under one version that never changes.</summary>
    public Task<VersionedPermissionGrants> GetVersionedAsync(
        IReadOnlyCollection<string> permissionNames,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var grants = permissionNames
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, _ => (bool?)true, StringComparer.Ordinal);

        return Task.FromResult(new VersionedPermissionGrants(grants, _Version));
    }

    /// <summary>Accepts every save and stores nothing, like the other writes of this manager.</summary>
    public Task<string> SetVersionedAsync(
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string version,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(_Version);
    }

    private const string _Version = "always-allow";
}
