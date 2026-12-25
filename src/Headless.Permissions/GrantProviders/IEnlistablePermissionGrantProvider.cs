// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Permissions;

/// <summary>
/// Optional capability of an <see cref="IPermissionGrantProvider" />: its writes can also run inside a caller's unit of
/// work. A provider that does not implement it keeps working, and <c>unit.Permissions</c> refuses it with
/// <see cref="NotSupportedException" />.
/// </summary>
/// <remarks>
/// Each member does what its <see cref="IPermissionGrantProvider" /> counterpart does, on the unit's own transaction, so
/// the unit's outcome alone decides whether the write happened. <see cref="StorePermissionGrantProvider" /> implements it.
/// </remarks>
public interface IEnlistablePermissionGrantProvider : IPermissionGrantProvider
{
    /// <summary>
    /// Grants or explicitly prohibits <paramref name="permissions"/> for the provider target inside
    /// <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="permissions">The permissions to write.</param>
    /// <param name="providerKey">The provider target.</param>
    /// <param name="isGranted"><see langword="true" /> to grant; <see langword="false" /> to prohibit.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the writes.</exception>
    Task SetEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<PermissionDefinition> permissions,
        string providerKey,
        bool isGranted,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Does what <see cref="IPermissionGrantProvider.SetVersionedAsync"/> does inside
    /// <paramref name="unitOfWork" />'s transaction, in one attempt.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="grants">
    /// The permissions and their new states, for the same group the version was read for; <see langword="null"/> clears
    /// the record.
    /// </param>
    /// <param name="providerKey">The provider target.</param>
    /// <param name="expectedVersion">The version <see cref="IPermissionGrantProvider.GetVersionedAsync"/> returned.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The group's version after the write, computed inside the unit's transaction.</returns>
    /// <exception cref="System.Data.DBConcurrencyException">The group changed after the version was read.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the writes.</exception>
    /// <exception cref="NotSupportedException">This provider's storage cannot write a versioned group inside a unit of work.</exception>
    Task<string> SetVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<PermissionDefinition, bool?>> grants,
        string providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Does what <see cref="IPermissionGrantProvider.UnsetAsync"/> does inside <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="permissionNames">The permission names to remove.</param>
    /// <param name="providerKey">The provider target.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The names whose records were removed; empty when the target stored none of them.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    Task<IReadOnlyList<string>> UnsetEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> permissionNames,
        string providerKey,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes every grant and prohibition this provider stores under <paramref name="providerKey"/> inside
    /// <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerKey">The provider target.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The names whose records were deleted; empty when the target stored none.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    Task<IReadOnlyList<string>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerKey,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes every grant and prohibition this provider stores under each of <paramref name="providerKeys"/> inside
    /// <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerKeys">The provider targets. An empty collection deletes nothing.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The deleted names per provider key; a key that stored nothing is absent.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Does what <see cref="IPermissionGrantProvider.DeleteByProviderKeyPrefixAsync"/> does inside
    /// <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerKeyPrefix">The literal prefix.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The deleted names per provider key; empty when no key matched.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    );
}
