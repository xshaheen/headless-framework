// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Permissions;

/// <summary>
/// Provides one unit-of-work handle bound to permission grant writes, returned by <c>unit.Permissions</c>. A grant,
/// denial, or delete made through it runs inside that unit's transaction, so it is kept only when the unit commits.
/// </summary>
/// <remarks>
/// One binding per unit, created on the first read of <c>unit.Permissions</c> and kept as unit-local state; it owns
/// nothing to dispose. The grant cache is cleared and <see cref="PermissionGrantChangedMessage" /> is published after
/// the unit commits, never at write time. The injected <see cref="IPermissionManager" /> stays autonomous: its writes
/// never join a unit.
/// </remarks>
public sealed class UnitOfWorkPermissions
{
    private readonly IUnitOfWorkPermissions _permissions;
    private readonly IUnitOfWork _unitOfWork;

    internal UnitOfWorkPermissions(IUnitOfWorkPermissions permissions, IUnitOfWork unitOfWork)
    {
        _permissions = permissions;
        _unitOfWork = unitOfWork;
    }

    /// <summary>Grants or explicitly denies one permission inside the bound unit's transaction.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="providerName">The grant provider name, for example <c>"User"</c> or <c>"Role"</c>.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    /// <param name="isGranted"><see langword="true" /> to grant; <see langword="false" /> to write an explicit denial.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="Headless.Primitives.ConflictException">The permission or provider is not defined, or the permission is disabled.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task SetAsync(
        Permission permission,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return _permissions.SetAsync(_unitOfWork, permission, providerName, providerKey, isGranted, cancellationToken);
    }

    /// <summary>Grants or explicitly denies several permissions inside the bound unit's transaction.</summary>
    /// <param name="permissions">The permissions.</param>
    /// <param name="providerName">The grant provider name, for example <c>"User"</c> or <c>"Role"</c>.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    /// <param name="isGranted"><see langword="true" /> to grant; <see langword="false" /> to write explicit denials.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="Headless.Primitives.ConflictException">A permission or the provider is not defined, or a permission is disabled.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task SetAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    )
    {
        return _permissions.SetAsync(_unitOfWork, permissions, providerName, providerKey, isGranted, cancellationToken);
    }

    /// <summary>
    /// Saves a group of permissions read with <see cref="IPermissionManager.GetVersionedAsync" /> inside
    /// the bound unit's transaction, only while the group still has that version.
    /// </summary>
    /// <param name="grants">
    /// The new state keyed by permission name, for exactly the names the version was read for: <see langword="true" />
    /// grants, <see langword="false" /> explicitly prohibits, and <see langword="null" /> clears the subject's record.
    /// </param>
    /// <param name="providerName">The grant provider name, for example <c>"User"</c> or <c>"Role"</c>.</param>
    /// <param name="providerKey">The subject key, as passed to <see cref="IPermissionManager.GetVersionedAsync" />.</param>
    /// <param name="expectedVersion">The <see cref="VersionedPermissionGrants.Version" /> the caller read.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The group's version after the write. It is current only once the unit commits.</returns>
    /// <remarks>
    /// The save works at any isolation level. No other transaction can change the group until the unit ends, so of two
    /// saves from one version, the second waits for the first and then fails, unless the first rolled back or changed
    /// nothing. The save is not retried.
    /// </remarks>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="grants" /> is empty, or <paramref name="expectedVersion" /> is empty or white space.</exception>
    /// <exception cref="Headless.Primitives.VersionMismatchException">
    /// The group changed after <paramref name="expectedVersion" /> was read, or the save lost to a concurrent write. Roll
    /// the unit back: the database may already have ended its transaction.
    /// </exception>
    /// <exception cref="Headless.Primitives.ConflictException">A permission or the provider is not defined, or a permission is disabled.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write a versioned group inside a unit of work.</exception>
    public Task<string> SetVersionedAsync(
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        return _permissions.SetVersionedAsync(
            _unitOfWork,
            grants,
            providerName,
            providerKey,
            expectedVersion,
            cancellationToken
        );
    }

    /// <summary>
    /// Removes the grant or explicit denial of one permission for a provider subject inside the bound unit's
    /// transaction, returning it to its undefined (inherited) state.
    /// </summary>
    public Task UnsetAsync(
        Permission permission,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return _permissions.UnsetAsync(_unitOfWork, permission, providerName, providerKey, cancellationToken);
    }

    /// <summary>
    /// Removes the grants or explicit denials of <paramref name="permissions" /> for a provider subject inside the
    /// bound unit's transaction, returning only those permissions to their undefined (inherited) state.
    /// </summary>
    public Task UnsetAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return _permissions.UnsetAsync(_unitOfWork, permissions, providerName, providerKey, cancellationToken);
    }

    /// <summary>Deletes every grant and denial of one provider subject inside the bound unit's transaction.</summary>
    /// <param name="providerName">The grant provider name.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task DeleteAsync(string providerName, string providerKey, CancellationToken cancellationToken = default)
    {
        return _permissions.DeleteAsync(_unitOfWork, providerName, providerKey, cancellationToken);
    }

    /// <summary>
    /// Deletes every grant and denial of all specified <paramref name="providerKeys" /> inside the bound unit's
    /// transaction.
    /// </summary>
    /// <param name="providerName">The grant provider name.</param>
    /// <param name="providerKeys">The provider-specific subject keys to delete. An empty collection does nothing.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task DeleteAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        return _permissions.DeleteAsync(_unitOfWork, providerName, providerKeys, cancellationToken);
    }

    /// <summary>
    /// Deletes every grant and denial whose provider key starts with <paramref name="providerKeyPrefix" /> inside the
    /// bound unit's transaction.
    /// </summary>
    /// <param name="providerName">The grant provider name.</param>
    /// <param name="providerKeyPrefix">The literal provider-key prefix to match.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task DeleteByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        return _permissions.DeleteByProviderKeyPrefixAsync(
            _unitOfWork,
            providerName,
            providerKeyPrefix,
            cancellationToken
        );
    }

    /// <summary>Grants a permission to a user inside the bound unit's transaction.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permission" /> or <paramref name="userId" /> is <see langword="null" />.</exception>
    public Task GrantToUserAsync(Permission permission, string userId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(userId);

        return SetAsync(permission, PermissionGrantProviderNames.User, userId, isGranted: true, cancellationToken);
    }

    /// <summary>Grants several permissions to a user inside the bound unit's transaction.</summary>
    /// <param name="permissions">The permissions.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permissions" /> or <paramref name="userId" /> is <see langword="null" />.</exception>
    public Task GrantToUserAsync(
        IReadOnlyCollection<Permission> permissions,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(userId);

        return SetAsync(permissions, PermissionGrantProviderNames.User, userId, isGranted: true, cancellationToken);
    }

    /// <summary>Writes an explicit denial of a permission for a user inside the bound unit's transaction.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permission" /> or <paramref name="userId" /> is <see langword="null" />.</exception>
    public Task RevokeFromUserAsync(Permission permission, string userId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(userId);

        return SetAsync(permission, PermissionGrantProviderNames.User, userId, isGranted: false, cancellationToken);
    }

    /// <summary>Writes an explicit denial of several permissions for a user inside the bound unit's transaction.</summary>
    /// <param name="permissions">The permissions.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permissions" /> or <paramref name="userId" /> is <see langword="null" />.</exception>
    public Task RevokeFromUserAsync(
        IReadOnlyCollection<Permission> permissions,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(userId);

        return SetAsync(permissions, PermissionGrantProviderNames.User, userId, isGranted: false, cancellationToken);
    }

    /// <summary>Grants a permission to a role inside the bound unit's transaction.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="roleName">The role name.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permission" /> or <paramref name="roleName" /> is <see langword="null" />.</exception>
    public Task GrantToRoleAsync(Permission permission, string roleName, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(roleName);

        return SetAsync(permission, PermissionGrantProviderNames.Role, roleName, isGranted: true, cancellationToken);
    }

    /// <summary>Grants several permissions to a role inside the bound unit's transaction.</summary>
    /// <param name="permissions">The permissions.</param>
    /// <param name="roleName">The role name.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permissions" /> or <paramref name="roleName" /> is <see langword="null" />.</exception>
    public Task GrantToRoleAsync(
        IReadOnlyCollection<Permission> permissions,
        string roleName,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(roleName);

        return SetAsync(permissions, PermissionGrantProviderNames.Role, roleName, isGranted: true, cancellationToken);
    }

    /// <summary>Writes an explicit denial of a permission for a role inside the bound unit's transaction.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="roleName">The role name.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permission" /> or <paramref name="roleName" /> is <see langword="null" />.</exception>
    public Task RevokeFromRoleAsync(
        Permission permission,
        string roleName,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(roleName);

        return SetAsync(permission, PermissionGrantProviderNames.Role, roleName, isGranted: false, cancellationToken);
    }

    /// <summary>Writes an explicit denial of several permissions for a role inside the bound unit's transaction.</summary>
    /// <param name="permissions">The permissions.</param>
    /// <param name="roleName">The role name.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permissions" /> or <paramref name="roleName" /> is <see langword="null" />.</exception>
    public Task RevokeFromRoleAsync(
        IReadOnlyCollection<Permission> permissions,
        string roleName,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(roleName);

        return SetAsync(permissions, PermissionGrantProviderNames.Role, roleName, isGranted: false, cancellationToken);
    }

    /// <summary>Removes a user's explicit grant or denial for a permission inside the bound unit's transaction.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permission" /> or <paramref name="userId" /> is <see langword="null" />.</exception>
    public Task UnsetForUserAsync(Permission permission, string userId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(userId);

        return UnsetAsync(permission, PermissionGrantProviderNames.User, userId, cancellationToken);
    }

    /// <summary>Removes a user's explicit grants or denials for several permissions inside the bound unit's transaction.</summary>
    /// <param name="permissions">The permissions.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permissions" /> or <paramref name="userId" /> is <see langword="null" />.</exception>
    public Task UnsetForUserAsync(
        IReadOnlyCollection<Permission> permissions,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(userId);

        return UnsetAsync(permissions, PermissionGrantProviderNames.User, userId, cancellationToken);
    }

    /// <summary>Removes a role's explicit grant or denial for a permission inside the bound unit's transaction.</summary>
    /// <param name="permission">The permission.</param>
    /// <param name="roleName">The role name.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permission" /> or <paramref name="roleName" /> is <see langword="null" />.</exception>
    public Task UnsetForRoleAsync(Permission permission, string roleName, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(roleName);

        return UnsetAsync(permission, PermissionGrantProviderNames.Role, roleName, cancellationToken);
    }

    /// <summary>Removes a role's explicit grants or denials for several permissions inside the bound unit's transaction.</summary>
    /// <param name="permissions">The permissions.</param>
    /// <param name="roleName">The role name.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="permissions" /> or <paramref name="roleName" /> is <see langword="null" />.</exception>
    public Task UnsetForRoleAsync(
        IReadOnlyCollection<Permission> permissions,
        string roleName,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(roleName);

        return UnsetAsync(permissions, PermissionGrantProviderNames.Role, roleName, cancellationToken);
    }
}
