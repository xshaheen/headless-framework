// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Context;

namespace Headless.Permissions;

/// <summary>
/// Resolves and mutates permission grants for a principal. Resolution is AWS IAM-style: an explicit
/// <c>Prohibited</c> from any grant provider denies the permission regardless of other grants, a permission
/// is granted when at least one provider grants it and none denies it, and the default is deny.
/// </summary>
public interface IPermissionManager
{
    /// <summary>
    /// Resolves the effective grant of a single permission for <paramref name="currentUser"/>.
    /// </summary>
    /// <param name="permission">The permission to evaluate.</param>
    /// <param name="currentUser">The principal whose grants (user id, roles, etc.) drive resolution.</param>
    /// <param name="providerName">
    /// When set (for example <see cref="PermissionGrantProviderNames.User"/> or
    /// <see cref="PermissionGrantProviderNames.Role"/>), restricts evaluation to that single grant provider;
    /// when <see langword="null"/>, all registered providers participate.
    /// </param>
    /// <returns>
    /// The resolution result. An undefined or disabled permission resolves to not-granted rather than
    /// throwing, so callers can rely on <see cref="GrantedPermissionResult.IsGranted"/> directly.
    /// </returns>
    Task<GrantedPermissionResult> GetAsync(
        Permission permission,
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Resolves the effective grant of every defined permission for <paramref name="currentUser"/>.
    /// </summary>
    /// <param name="providerName">When set, restricts evaluation to that single grant provider; otherwise all providers participate.</param>
    Task<IReadOnlyList<GrantedPermissionResult>> GetAllAsync(
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Resolves the effective grant of the given permissions for <paramref name="currentUser"/>. Names that are
    /// not defined are returned as not-granted (they do not throw), so the result always contains one entry per
    /// requested name.
    /// </summary>
    /// <param name="providerName">When set, restricts evaluation to that single grant provider; otherwise all providers participate.</param>
    Task<IReadOnlyList<GrantedPermissionResult>> GetAllAsync(
        IReadOnlyCollection<Permission> permissions,
        ICurrentUser currentUser,
        string? providerName = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Grants (<paramref name="isGranted"/> = <see langword="true"/>) or explicitly prohibits
    /// (<see langword="false"/>) a permission for a provider target, identified by <paramref name="providerName"/>
    /// (e.g. <c>"User"</c>/<c>"Role"</c>) and <paramref name="providerKey"/> (the user id, role name, etc.).
    /// </summary>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// Thrown when the permission is not defined, is disabled, restricts its providers and does not allow
    /// <paramref name="providerName"/>, or when no grant provider with that name is registered.
    /// </exception>
    Task SetAndCommitAsync(
        Permission permission,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Batch overload of <see cref="SetAndCommitAsync(Permission, string, string, bool, CancellationToken)"/> applying the same
    /// grant/prohibit state to every name. The change is rejected as a whole (no partial application) if any name
    /// fails validation.
    /// </summary>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// Thrown when any permission is not defined, is disabled, restricts its providers and does not allow
    /// <paramref name="providerName"/>, or when no grant provider with that name is registered.
    /// </exception>
    Task SetAndCommitAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads what a group of permissions holds for one provider target (for example a role) together with the group's
    /// version, for an edit form that saves it back with <see cref="SetVersionedAndCommitAsync"/>.
    /// </summary>
    /// <param name="permissions">The permissions of the group. Save back exactly this set.</param>
    /// <param name="providerName">The grant provider, for example <c>"Role"</c> or <c>"User"</c>.</param>
    /// <param name="providerKey">The target, for example the role name or the user id.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>
    /// One entry per requested permission, read from storage rather than the cache, in the current tenant, and the
    /// group's version. The grants are what the target itself holds, not the user's effective result.
    /// </returns>
    /// <remarks>
    /// The version changes when any permission of the group is granted, prohibited, or cleared for the target, through
    /// any write member. A write that leaves a permission in the state it already had stores nothing and keeps the
    /// version. It is the same for every caller of the same names, target, and tenant, so it serves as an HTTP
    /// <c>ETag</c>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="permissions"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="permissions"/> is empty.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// A permission is not defined, is disabled, or does not allow <paramref name="providerName"/>, or no grant
    /// provider with that name is registered.
    /// </exception>
    /// <exception cref="NotSupportedException">The provider's storage cannot version its grants.</exception>
    Task<VersionedPermissionGrants> GetVersionedAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Saves a group of permissions read with <see cref="GetVersionedAsync"/>, unless any of them changed for the
    /// target after that read.
    /// </summary>
    /// <param name="grants">
    /// The new state keyed by permission name, for exactly the names the version was read for: <see langword="true"/>
    /// grants, <see langword="false"/> explicitly prohibits, and <see langword="null"/> clears the target's record.
    /// </param>
    /// <param name="providerName">The grant provider, for example <c>"Role"</c>.</param>
    /// <param name="providerKey">The target, as passed to <see cref="GetVersionedAsync"/>.</param>
    /// <param name="expectedVersion">The <see cref="VersionedPermissionGrants.Version"/> the caller read.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <remarks>
    /// The check and the write run in one transaction that locks the target against every other write to it in the same
    /// tenant. Of two saves that change the same group from one version, at most one succeeds. An unchanged save writes
    /// nothing and preserves the token. A successful save announces one <see cref="PermissionGrantChangedMessage"/>. The
    /// returned token is computed inside the transaction.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="grants"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="grants"/> is empty, or <paramref name="expectedVersion"/> is empty or white space.</exception>
    /// <exception cref="Headless.Primitives.VersionMismatchException">
    /// The group changed after <paramref name="expectedVersion"/> was read (subclass of <see cref="Headless.Primitives.ConflictException"/>
    /// with error code <c>g:permission_version_mismatch</c>, also raised when the names differ from the ones read). The
    /// Headless API exception handler maps this to 412 (<c>g:precondition_failed</c>) when the endpoint accepted an
    /// <c>If-Match</c> tag, and to 409 otherwise.
    /// </exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// A permission is not defined, is disabled, or does not allow <paramref name="providerName"/>, or no grant provider
    /// with that name is registered.
    /// </exception>
    /// <exception cref="NotSupportedException">The provider's storage cannot version its grants.</exception>
    Task<string> SetVersionedAndCommitAsync(
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Removes the grant or explicit prohibition recorded for a single permission on the given provider target,
    /// returning it to its undefined (inherited) state.
    /// </summary>
    /// <remarks>
    /// A name that is no longer defined is accepted, so an application can remove the grant of a permission it retired;
    /// unsetting a name with no grant does nothing. <see cref="SetAndCommitAsync(Permission, string, string, bool, CancellationToken)"/>
    /// still refuses an undefined name.
    /// </remarks>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// No grant provider with <paramref name="providerName"/> is registered, or the permission is defined but disabled or
    /// does not allow <paramref name="providerName"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName"/> or <paramref name="providerKey"/> is text some provider would not keep unchanged as a key.
    /// </exception>
    Task UnsetAndCommitAsync(
        Permission permission,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Removes the grants or explicit prohibitions recorded for <paramref name="permissions"/> on the given
    /// provider target, returning only those permissions to their undefined (inherited) state while leaving other
    /// grants intact.
    /// </summary>
    /// <remarks>
    /// Names that are no longer defined are accepted, so an application can remove the grants of permissions it retired;
    /// a name with no grant is skipped.
    /// </remarks>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// No grant provider with <paramref name="providerName"/> is registered, or a defined permission is disabled or does
    /// not allow <paramref name="providerName"/>.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="permissions"/> is empty, or <paramref name="providerName"/> or <paramref name="providerKey"/>
    /// is text some provider would not keep unchanged as a key.
    /// </exception>
    Task UnsetAndCommitAsync(
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Removes every permission grant (both grants and explicit prohibitions) recorded for the given provider
    /// target. Typically called when a user or role itself is deleted.
    /// </summary>
    /// <remarks>
    /// The provider registered under <paramref name="providerName"/> deletes its own records. For a name no provider is
    /// registered under, the records left in the grant store are deleted, so an application can clean up after a provider
    /// it retired. The other bulk deletes follow the same rule.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName"/> or <paramref name="providerKey"/> is text some provider would not keep unchanged as a key.
    /// </exception>
    Task DeleteAndCommitAsync(string providerName, string providerKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes every permission grant (both grants and explicit prohibitions) recorded for all specified
    /// <paramref name="providerKeys"/> of <paramref name="providerName"/> in the current tenant, updating the grant
    /// cache and announcing each affected subject.
    /// </summary>
    /// <param name="providerName">The grant provider name.</param>
    /// <param name="providerKeys">The provider-specific subject keys to delete. An empty collection does nothing.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> or <paramref name="providerKeys"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName"/> or any key in <paramref name="providerKeys"/> is empty or text some provider
    /// would not keep unchanged as a key.
    /// </exception>
    Task DeleteAndCommitAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Removes every permission grant (both grants and explicit prohibitions) whose provider key starts with
    /// <paramref name="providerKeyPrefix"/> for <paramref name="providerName"/> in the current tenant, updating the
    /// grant cache and announcing each affected subject. Typically used for composite provider keys such as
    /// <c>"{workspaceId}:{userId}"</c> when the owning scope is deleted.
    /// </summary>
    /// <param name="providerName">The grant provider name.</param>
    /// <param name="providerKeyPrefix">
    /// The literal provider-key prefix to match. SQL <c>LIKE</c> wildcard characters (<c>%</c>, <c>_</c>, <c>[</c>,
    /// <c>\</c>) are matched literally. Must not be empty or whitespace.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> or <paramref name="providerKeyPrefix"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName"/> or <paramref name="providerKeyPrefix"/> is empty, whitespace, or text some
    /// provider would not keep unchanged as a key.
    /// </exception>
    Task DeleteByProviderKeyPrefixAndCommitAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    );
}
