// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;

namespace Headless.Permissions.Testing;

/// <summary>Always allows for any permission.</summary>
public sealed class AlwaysAllowPermissionManager(IPermissionDefinitionManager definitionManager) : IPermissionManager
{
    public Task<GrantedPermissionResult> GetAsync(
        Permission permission,
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(new GrantedPermissionResult(permission.Name, isGranted: true));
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
        IReadOnlyCollection<Permission> permissions,
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(permissions);
        Argument.IsNotNull(currentUser);

        if (permissions.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<GrantedPermissionResult>>([]);
        }

        return Task.FromResult<IReadOnlyList<GrantedPermissionResult>>(
            Argument
                .HasNoNulls(permissions)
                .Select(x => x.Name)
                .Distinct(StringComparer.Ordinal)
                .Select(name => new GrantedPermissionResult(name, isGranted: true))
                .ToList()
        );
    }

    public Task SetAndCommitAsync(
        Permission permission,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task SetAndCommitAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task UnsetAndCommitAsync(
        Permission permission,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task UnsetAndCommitAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task DeleteAndCommitAsync(
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task DeleteAndCommitAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    public Task DeleteByProviderKeyPrefixAndCommitAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        return Task.CompletedTask;
    }

    /// <summary>Reports every requested permission granted, under one version that never changes.</summary>
    public Task<VersionedPermissionGrants> GetVersionedAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        var grants = permissions
            .Select(permission => permission.Name)
            .Distinct(StringComparer.Ordinal)
            .ToDictionary(name => name, _ => (bool?)true, StringComparer.Ordinal);

        return Task.FromResult(new VersionedPermissionGrants(grants, _Version));
    }

    /// <summary>Accepts every save and stores nothing, like the other writes of this manager.</summary>
    public Task<string> SetVersionedAndCommitAsync(
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        return Task.FromResult(_Version);
    }

    private const string _Version = "always-allow";
}
