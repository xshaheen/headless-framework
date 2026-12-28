// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;

namespace Headless.Permissions;

/// <summary>
/// Plug-in point for a single grant resolution strategy. The framework ships <see cref="UserPermissionGrantProvider"/>
/// and <see cref="RolePermissionGrantProvider"/> and calls each registered provider during resolution.
/// An explicit <c>Prohibited</c> result from any provider overrides grants from all others.
/// </summary>
/// <remarks>
/// The write and delete members are required, because <see cref="IPermissionManager"/> routes every one of them to the
/// provider that owns the name. A provider whose writes can run inside a unit of work also implements
/// <see cref="IEnlistablePermissionGrantProvider"/>.
/// </remarks>
public interface IPermissionGrantProvider
{
    /// <summary>
    /// Unique name that identifies this provider (e.g. <c>"User"</c> or <c>"Role"</c>).
    /// Used as the <c>providerName</c> argument to <see cref="IPermissionGrantStore"/> and
    /// <see cref="IPermissionManager.SetAndCommitAsync(Permission, string, string, bool, CancellationToken)"/>.
    /// Two registered providers must not share the same name.
    /// </summary>
    string Name { get; }

    /// <summary>Checks the grant status of a single permission for the current user.</summary>
    Task<PermissionGrantResult> CheckAsync(
        PermissionDefinition permission,
        ICurrentUser currentUser,
        CancellationToken cancellationToken = default
    );

    /// <summary>Checks the grant status of multiple permissions for the current user in a single call.</summary>
    Task<MultiplePermissionGrantStatusResult> CheckAsync(
        IReadOnlyCollection<PermissionDefinition> permissions,
        ICurrentUser currentUser,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Grants (<paramref name="isGranted"/> = <see langword="true"/>) or explicitly prohibits
    /// (<see langword="false"/>) a permission for the provider target identified by
    /// <paramref name="providerKey"/> (for example a user id or role name).
    /// </summary>
    Task SetAsync(
        PermissionDefinition permission,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    );

    /// <summary>Batch overload of <see cref="SetAsync(PermissionDefinition, string, bool, CancellationToken)"/>.</summary>
    Task SetAsync(
        IReadOnlyCollection<PermissionDefinition> permissions,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Removes the grant or prohibition stored for each of <paramref name="permissionNames"/> under
    /// <paramref name="providerKey"/>. A name may belong to a permission the application no longer defines.
    /// </summary>
    /// <param name="permissionNames">The permission names to remove.</param>
    /// <param name="providerKey">The provider target, for example a role name.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The names whose records were removed; empty when the target stored none of them.</returns>
    Task<IReadOnlyList<string>> UnsetAsync(
        IReadOnlyCollection<string> permissionNames,
        string providerKey,
        CancellationToken cancellationToken
    );

    /// <summary>Deletes every grant and prohibition this provider stores under <paramref name="providerKey"/>.</summary>
    /// <param name="providerKey">The provider target, for example a role name.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The names whose records were deleted; empty when the target stored none.</returns>
    Task<IReadOnlyList<string>> DeleteAllAsync(string providerKey, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes every grant and prohibition this provider stores under each of <paramref name="providerKeys"/> as one
    /// operation.
    /// </summary>
    /// <remarks>
    /// <see cref="IPermissionManager"/> announces the deleted names this returns. A call that deletes some keys and then
    /// throws leaves those deletes unannounced, so a peer keeps serving the grants it cached.
    /// </remarks>
    /// <param name="providerKeys">The provider targets.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The deleted names per provider key; a key that stored nothing is absent.</returns>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllAsync(
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes every grant and prohibition this provider stores under a key that starts with
    /// <paramref name="providerKeyPrefix"/>, matched literally and ordinally.
    /// </summary>
    /// <param name="providerKeyPrefix">The literal prefix.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The deleted names per provider key; empty when no key matched.</returns>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerKeyPrefix,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Reads the grants this provider stores for <paramref name="permissions"/> under <paramref name="providerKey"/>,
    /// with the version of that group.
    /// </summary>
    /// <param name="permissions">The permission definitions of the group.</param>
    /// <param name="providerKey">The provider target, for example a role name.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>One entry per permission and the version.</returns>
    /// <exception cref="NotSupportedException">This provider cannot version its grants.</exception>
    Task<VersionedPermissionGrants> GetVersionedAsync(
        IReadOnlyCollection<PermissionDefinition> permissions,
        string providerKey,
        CancellationToken cancellationToken = default
    )
    {
        throw _NotVersioned();
    }

    /// <summary>
    /// Brings each permission to its state (<see langword="true"/> grant, <see langword="false"/> prohibit,
    /// <see langword="null"/> clear), but only while the group still has <paramref name="expectedVersion"/>.
    /// </summary>
    /// <param name="grants">The definitions and their states; the same group the version was read for.</param>
    /// <param name="providerKey">The provider target, for example a role name.</param>
    /// <param name="expectedVersion">The version <see cref="GetVersionedAsync"/> returned.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="System.Data.DBConcurrencyException">The group changed after the version was read.</exception>
    /// <exception cref="NotSupportedException">This provider cannot version its grants.</exception>
    Task<string> SetVersionedAsync(
        IReadOnlyList<KeyValuePair<PermissionDefinition, bool?>> grants,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        throw _NotVersioned();
    }

    private NotSupportedException _NotVersioned()
    {
        return new NotSupportedException(
            $"The permission grant provider '{Name}' cannot read or write a versioned group. Derive it from "
                + "StorePermissionGrantProvider, or implement GetVersionedAsync and SetVersionedAsync."
        );
    }
}
