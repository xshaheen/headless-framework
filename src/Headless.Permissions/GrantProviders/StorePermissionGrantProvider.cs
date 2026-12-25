// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;
using Headless.UnitOfWork;

namespace Headless.Permissions;

/// <summary>
/// Base class for grant providers that delegate storage to <see cref="IPermissionGrantStore"/>.
/// Subclasses implement <see cref="CheckAsync(IReadOnlyCollection{PermissionDefinition}, ICurrentUser, CancellationToken)"/>
/// to translate the current principal into a provider key (user id, role name, etc.) and query the store.
/// <see cref="SetAsync(PermissionDefinition, string, bool, CancellationToken)"/> routes to
/// <see cref="IPermissionGrantStore.GrantAsync(string, string, string, CancellationToken)"/> or
/// <see cref="IPermissionGrantStore.RevokeAsync(string, string, string, CancellationToken)"/> based on
/// <c>isGranted</c>.
/// </summary>
public abstract class StorePermissionGrantProvider(IPermissionGrantStore grantStore)
    : IEnlistablePermissionGrantProvider
{
    /// <inheritdoc/>
    public abstract string Name { get; }

    internal IPermissionGrantStore Store { get; } = grantStore;

    /// <inheritdoc/>
    public async Task<PermissionGrantResult> CheckAsync(
        PermissionDefinition permission,
        ICurrentUser currentUser,
        CancellationToken cancellationToken = default
    )
    {
        var result = await CheckAsync([permission], currentUser, cancellationToken).ConfigureAwait(false);

        return result.Statuses.Values.First();
    }

    public abstract Task<MultiplePermissionGrantStatusResult> CheckAsync(
        IReadOnlyCollection<PermissionDefinition> permissions,
        ICurrentUser currentUser,
        CancellationToken cancellationToken = default
    );

    public Task SetAsync(
        PermissionDefinition permission,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return isGranted
            ? Store.GrantAsync(permission.Name, Name, providerKey, cancellationToken)
            : Store.RevokeAsync(permission.Name, Name, providerKey, cancellationToken);
    }

    public Task SetAsync(
        IReadOnlyCollection<PermissionDefinition> permissions,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        var names = permissions.Select(x => x.Name).ToArray();

        return isGranted
            ? Store.GrantAsync(names, Name, providerKey, cancellationToken)
            : Store.RevokeAsync(names, Name, providerKey, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> UnsetAsync(
        IReadOnlyCollection<string> permissionNames,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        return Store.UnsetAsync(permissionNames, Name, providerKey, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> DeleteAllAsync(string providerKey, CancellationToken cancellationToken)
    {
        return Store.DeleteAsync(Name, providerKey, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllAsync(
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        return Store.DeleteAsync(Name, providerKeys, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        return Store.DeleteByProviderKeyPrefixAsync(Name, providerKeyPrefix, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> UnsetEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> permissionNames,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        return Store.UnsetEnlistedAsync(unitOfWork, permissionNames, Name, providerKey, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerKey,
        CancellationToken cancellationToken
    )
    {
        return Store.DeleteEnlistedAsync(unitOfWork, Name, providerKey, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        return Store.DeleteEnlistedAsync(unitOfWork, Name, providerKeys, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        return Store.DeleteByProviderKeyPrefixEnlistedAsync(unitOfWork, Name, providerKeyPrefix, cancellationToken);
    }

    /// <inheritdoc/>
    public Task SetEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<PermissionDefinition> permissions,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken
    )
    {
        var names = permissions.Select(x => x.Name).ToArray();

        return isGranted
            ? Store.GrantEnlistedAsync(unitOfWork, names, Name, providerKey, cancellationToken)
            : Store.RevokeEnlistedAsync(unitOfWork, names, Name, providerKey, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<VersionedPermissionGrants> GetVersionedAsync(
        IReadOnlyCollection<PermissionDefinition> permissions,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return Store.GetVersionedAsync([.. permissions.Select(x => x.Name)], Name, providerKey, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<string> SetVersionedAsync(
        IReadOnlyList<KeyValuePair<PermissionDefinition, bool?>> grants,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        var grantsByName = new Dictionary<string, bool?>(grants.Count, StringComparer.Ordinal);

        foreach (var (permission, isGranted) in grants)
        {
            grantsByName[permission.Name] = isGranted;
        }

        return Store.SetVersionedAsync(grantsByName, Name, providerKey, expectedVersion, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<string> SetVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<PermissionDefinition, bool?>> grants,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    )
    {
        var grantsByName = new Dictionary<string, bool?>(grants.Count, StringComparer.Ordinal);

        foreach (var (permission, isGranted) in grants)
        {
            grantsByName[permission.Name] = isGranted;
        }

        return Store.SetVersionedEnlistedAsync(
            unitOfWork,
            grantsByName,
            Name,
            providerKey,
            expectedVersion,
            cancellationToken
        );
    }
}
