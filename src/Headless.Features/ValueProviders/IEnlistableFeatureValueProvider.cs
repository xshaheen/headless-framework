// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Features;

/// <summary>
/// Optional capability of an <see cref="IFeatureValueProvider" />: its writes can also run inside a caller's unit of
/// work. A provider that does not implement it keeps working, and <c>unit.Features</c> refuses it with
/// <see cref="NotSupportedException" />.
/// </summary>
/// <remarks>
/// Each member does what its <see cref="IFeatureValueProvider" /> counterpart does, on the unit's own transaction, so the
/// unit's outcome alone decides whether the write happened. <see cref="StoreFeatureValueProvider" /> implements it.
/// </remarks>
public interface IEnlistableFeatureValueProvider : IFeatureValueProvider
{
    /// <summary>
    /// Persists <paramref name="values"/> under <paramref name="providerKey"/> inside <paramref name="unitOfWork" />'s
    /// transaction; a <see langword="null"/> value clears the feature.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="values">The feature definitions and the values to store.</param>
    /// <param name="providerKey">An optional key that qualifies the scope (e.g. tenant or edition identifier).</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">
    /// The unit cannot host the writes, or this provider requires a provider key (for example an edition write),
    /// <paramref name="providerKey"/> is <see langword="null"/>, and no scope key is active.
    /// </exception>
    Task SetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<FeatureDefinition, string?>> values,
        string? providerKey,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes every value this provider stores under <paramref name="providerKey"/> inside
    /// <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerKey">An optional key that qualifies the scope (e.g. tenant or edition identifier).</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The names whose values were deleted; empty when the scope stored none.</returns>
    /// <exception cref="InvalidOperationException">
    /// The unit cannot host the delete, or this provider requires a provider key (for example an edition write),
    /// <paramref name="providerKey"/> is <see langword="null"/>, and no scope key is active.
    /// </exception>
    Task<IReadOnlyList<string>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        string? providerKey,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes every value this provider stores under each of <paramref name="providerKeys"/> inside
    /// <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerKeys">The provider-specific scope keys to delete. An empty collection does nothing.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The deleted names per provider key; a key that stored nothing is absent.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken
    )
    {
        if (providerKeys.Count == 0)
        {
            UnitOfWorkEnlistment.RequireActive(unitOfWork, "enlisted feature delete");

            return new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        }

        var removedByKey = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        foreach (var providerKey in providerKeys.Distinct(StringComparer.Ordinal))
        {
            var removed = await DeleteAllEnlistedAsync(unitOfWork, providerKey, cancellationToken)
                .ConfigureAwait(false);

            if (removed.Count > 0)
            {
                removedByKey[providerKey] = removed;
            }
        }

        return removedByKey;
    }

    /// <summary>
    /// Does what <see cref="IFeatureValueProvider.DeleteByProviderKeyPrefixAsync"/> does inside
    /// <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerKeyPrefix">The literal provider-key prefix.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The deleted names per provider key; empty when no key matched.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">This provider does not support prefix deletion inside a unit of work.</exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixEnlistedAsync(
        IUnitOfWork unitOfWork,
        string providerKeyPrefix,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException(
            $"The feature value provider '{Name}' cannot delete values by provider key prefix inside a unit of work. "
                + $"Derive it from {nameof(StoreFeatureValueProvider)}, or implement "
                + $"{nameof(DeleteByProviderKeyPrefixEnlistedAsync)}."
        );
    }

    /// <summary>
    /// Persists <paramref name="values"/> like <see cref="SetAllEnlistedAsync"/>, but only while their group still has
    /// <paramref name="expectedVersion"/>.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="values">The feature definitions and the values to store; the same group the version was read for.</param>
    /// <param name="providerKey">An optional key that qualifies the scope (e.g. tenant or edition identifier).</param>
    /// <param name="expectedVersion">The version <see cref="IFeatureValueProvider.GetAllVersionedAsync"/> returned.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The group's version after the write, computed inside the unit's transaction.</returns>
    /// <exception cref="System.Data.DBConcurrencyException">The group changed after the version was read.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit cannot host the writes, or this provider requires a provider key (for example an edition write),
    /// <paramref name="providerKey"/> is <see langword="null"/>, and no scope key is active.
    /// </exception>
    /// <exception cref="NotSupportedException">This provider cannot write a versioned group inside a unit of work.</exception>
    Task<string> SetAllVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<FeatureDefinition, string?>> values,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    );
}
