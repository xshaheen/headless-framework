// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.UnitOfWork;

namespace Headless.Permissions;

/// <summary>
/// Defines the enlisted grant writes behind <c>unit.Permissions</c>: every read and write of a call runs inside the
/// unit's own transaction, so the unit's rollback discards the change and its commit makes it durable.
/// </summary>
/// <remarks>
/// A singleton registered by <c>AddHeadlessPermissions</c>. It holds no unit: the caller's handle arrives per call,
/// and the call refuses, before any write, a unit that is no longer active, carries no live relational transaction,
/// or targets another database than the configured storage. The grant cache is cleared and
/// <see cref="PermissionGrantChangedMessage" /> is published only after the unit commits; a rolled-back unit does
/// neither. Application code reaches it through <c>unit.Permissions</c> rather than directly. Each member takes what the
/// <see cref="IPermissionManager" /> write of that name takes, plus the unit.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IUnitOfWorkPermissions : IUnitOfWorkFeature
{
    /// <summary>Grants or explicitly denies one permission inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="permission">The permission.</param>
    /// <param name="providerName">The grant provider name, for example <c>"User"</c> or <c>"Role"</c>.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    /// <param name="isGranted"><see langword="true" /> to grant; <see langword="false" /> to write an explicit denial.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="unitOfWork" /> is <see langword="null" />.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">The permission or provider is not defined, or the permission is disabled.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task SetAsync(
        IUnitOfWork unitOfWork,
        Permission permission,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    );

    /// <summary>Grants or explicitly denies several permissions inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="permissions">The permissions.</param>
    /// <param name="providerName">The grant provider name, for example <c>"User"</c> or <c>"Role"</c>.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    /// <param name="isGranted"><see langword="true" /> to grant; <see langword="false" /> to write explicit denials.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="unitOfWork" /> is <see langword="null" />.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">A permission or the provider is not defined, or a permission is disabled.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task SetAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Saves a group of permissions read with <see cref="IPermissionManager.GetVersionedAsync" /> inside
    /// <paramref name="unitOfWork" />'s transaction, only while the group still has that version.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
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
    Task<string> SetVersionedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, bool?> grants,
        string providerName,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Removes the grant or explicit denial recorded for one permission on one provider subject inside
    /// <paramref name="unitOfWork" />'s transaction, returning it to its undefined (inherited) state. A permission that is
    /// no longer defined is accepted, so the grant of a retired one can be removed; one with no grant does nothing.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="unitOfWork" /> is <see langword="null" />.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// No grant provider with that name is registered, or the permission is defined but disabled or does not allow the
    /// provider.
    /// </exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task UnsetAsync(
        IUnitOfWork unitOfWork,
        Permission permission,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Removes the grants or explicit denials recorded for <paramref name="permissions" /> on one provider subject
    /// inside <paramref name="unitOfWork" />'s transaction, returning only those permissions to their undefined
    /// (inherited) state while leaving other grants intact. Permissions that are no longer defined are accepted.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="unitOfWork" /> or <paramref name="permissions" /> is <see langword="null" />.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// No grant provider with that name is registered, or a defined permission is disabled or does not allow the
    /// provider.
    /// </exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task UnsetAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<Permission> permissions,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes every grant and denial of one provider subject inside <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerName">The grant provider name.</param>
    /// <param name="providerKey">The provider-specific subject key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="unitOfWork" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task DeleteAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes every grant and denial of all specified <paramref name="providerKeys" /> for
    /// <paramref name="providerName" /> inside <paramref name="unitOfWork" />'s transaction, syncing the grant cache
    /// and announcing affected subjects after the unit commits.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerName">The grant provider name.</param>
    /// <param name="providerKeys">The provider-specific subject keys to delete. An empty collection does nothing.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="unitOfWork" />, <paramref name="providerName" />, or <paramref name="providerKeys" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task DeleteAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes every grant and denial whose provider key starts with <paramref name="providerKeyPrefix" /> for
    /// <paramref name="providerName" /> inside <paramref name="unitOfWork" />'s transaction, syncing the grant cache
    /// and announcing affected subjects after the unit commits.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerName">The grant provider name.</param>
    /// <param name="providerKeyPrefix">The literal provider-key prefix to match.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="unitOfWork" />, <paramref name="providerName" />, or <paramref name="providerKeyPrefix" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task DeleteByProviderKeyPrefixAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    );
}
