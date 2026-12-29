// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Features;

/// <summary>Read-write contract for a feature value provider; extends <see cref="IFeatureValueReadProvider"/> with mutation operations.</summary>
/// <remarks>
/// Core mutation members (<see cref="SetAsync"/>, <see cref="ClearAsync"/>, and
/// <see cref="DeleteAllAsync(string?, CancellationToken)"/>) are required. A provider whose writes can run inside a
/// unit of work also implements <see cref="IEnlistableFeatureValueProvider"/>.
/// </remarks>
public interface IFeatureValueProvider : IFeatureValueReadProvider
{
    /// <summary>Persists <paramref name="value"/> for <paramref name="feature"/> under <paramref name="providerKey"/>.</summary>
    /// <param name="feature">The feature definition whose value is being set.</param>
    /// <param name="value">The new value to store.</param>
    /// <param name="providerKey">An optional key that qualifies the scope (e.g. tenant or edition identifier).</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">
    /// This provider requires a provider key (for example an edition write), <paramref name="providerKey"/> is
    /// <see langword="null"/>, and no scope key is active.
    /// </exception>
    Task SetAsync(
        FeatureDefinition feature,
        string value,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>Removes the stored value of <paramref name="feature"/> for <paramref name="providerKey"/>, reverting to the fallback value.</summary>
    /// <param name="feature">The feature definition whose value should be cleared.</param>
    /// <param name="providerKey">An optional key that qualifies the scope.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">
    /// This provider requires a provider key (for example an edition write), <paramref name="providerKey"/> is
    /// <see langword="null"/>, and no scope key is active.
    /// </exception>
    Task ClearAsync(FeatureDefinition feature, string? providerKey, CancellationToken cancellationToken = default);

    /// <summary>Deletes every value this provider stores under <paramref name="providerKey"/> as one operation.</summary>
    /// <param name="providerKey">An optional key that qualifies the scope (e.g. tenant or edition identifier).</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The names whose values were deleted; empty when the scope stored none.</returns>
    /// <exception cref="InvalidOperationException">
    /// This provider requires a provider key (for example an edition write), <paramref name="providerKey"/> is
    /// <see langword="null"/>, and no scope key is active.
    /// </exception>
    Task<IReadOnlyList<string>> DeleteAllAsync(string? providerKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every value this provider stores under each of <paramref name="providerKeys"/> as one operation.
    /// </summary>
    /// <remarks>
    /// The default implementation calls <see cref="DeleteAllAsync(string?, CancellationToken)"/> once per distinct key;
    /// override it when the backing source can apply the batch in one operation, as
    /// <see cref="StoreFeatureValueProvider"/> does.
    /// </remarks>
    /// <param name="providerKeys">The provider-specific scope keys to delete.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The deleted names per provider key; a key that stored nothing is absent.</returns>
    async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteAllAsync(
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        var removedByKey = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        foreach (var providerKey in providerKeys.Distinct(StringComparer.Ordinal))
        {
            var removed = await DeleteAllAsync(providerKey, cancellationToken).ConfigureAwait(false);

            if (removed.Count > 0)
            {
                removedByKey[providerKey] = removed;
            }
        }

        return removedByKey;
    }

    /// <summary>
    /// Deletes every value this provider stores under a key that starts with <paramref name="providerKeyPrefix"/>,
    /// matched literally and ordinally.
    /// </summary>
    /// <param name="providerKeyPrefix">The literal provider-key prefix.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The deleted names per provider key; empty when no key matched.</returns>
    /// <exception cref="NotSupportedException">This provider does not support prefix deletion.</exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException(
            $"The feature value provider '{Name}' cannot delete values by provider key prefix. Derive it from "
                + $"{nameof(StoreFeatureValueProvider)}, or implement {nameof(DeleteByProviderKeyPrefixAsync)}."
        );
    }

    /// <summary>Stores or clears several values for <paramref name="providerKey"/> as one write.</summary>
    /// <remarks>
    /// <c>IFeatureManager.SetAndCommitAsync</c> routes every write through this member. The default implementation calls
    /// <see cref="SetAsync"/> and <see cref="ClearAsync"/> once per entry, so a failure part-way leaves the earlier
    /// entries written; override it when the backing source can apply the whole batch atomically, as
    /// <see cref="StoreFeatureValueProvider"/> does.
    /// </remarks>
    /// <param name="values">The values to write, each paired with its definition. A <see langword="null"/> value clears the feature.</param>
    /// <param name="providerKey">An optional key that qualifies the scope (e.g. tenant or edition identifier).</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <exception cref="InvalidOperationException">
    /// This provider requires a provider key (for example an edition write), <paramref name="providerKey"/> is
    /// <see langword="null"/>, and no scope key is active.
    /// </exception>
    async Task SetAllAsync(
        IReadOnlyList<KeyValuePair<FeatureDefinition, string?>> values,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        foreach (var (feature, value) in values)
        {
            if (value is null)
            {
                await ClearAsync(feature, providerKey, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await SetAsync(feature, value, providerKey, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Reads the values this provider stores for <paramref name="features"/> under <paramref name="providerKey"/>, with
    /// the version of that group.
    /// </summary>
    /// <param name="features">The feature definitions of the group.</param>
    /// <param name="providerKey">Optional scoping key (e.g. a tenant or edition identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>One entry per feature, holding the stored value or <see langword="null"/>, and the version.</returns>
    /// <exception cref="NotSupportedException">This provider cannot version its values.</exception>
    Task<VersionedFeatureValues> GetAllVersionedAsync(
        IReadOnlyList<FeatureDefinition> features,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        throw _NotVersioned();
    }

    /// <summary>
    /// Persists <paramref name="values"/> like <see cref="SetAllAsync"/>, but only while their group still has
    /// <paramref name="expectedVersion"/>.
    /// </summary>
    /// <param name="values">The feature definitions and the values to store; the same group the version was read for.</param>
    /// <param name="providerKey">Optional scoping key (e.g. a tenant or edition identifier).</param>
    /// <param name="expectedVersion">The version <see cref="GetAllVersionedAsync"/> returned.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="System.Data.DBConcurrencyException">The group changed after the version was read.</exception>
    /// <exception cref="InvalidOperationException">
    /// This provider requires a provider key (for example an edition write), <paramref name="providerKey"/> is
    /// <see langword="null"/>, and no scope key is active.
    /// </exception>
    /// <exception cref="NotSupportedException">This provider cannot version its values.</exception>
    Task<string> SetAllVersionedAsync(
        IReadOnlyList<KeyValuePair<FeatureDefinition, string?>> values,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        throw _NotVersioned();
    }

    private NotSupportedException _NotVersioned()
    {
        return new NotSupportedException(
            $"The feature value provider '{Name}' cannot read or write a versioned group. Derive it from "
                + "StoreFeatureValueProvider, or implement GetAllVersionedAsync and SetAllVersionedAsync."
        );
    }
}

/// <summary>Read-only contract for a feature value provider that can resolve and contextually scope feature values.</summary>
public interface IFeatureValueReadProvider
{
    /// <summary>Gets the unique name that identifies this provider (e.g. <c>"Tenant"</c>, <c>"Edition"</c>).</summary>
    string Name { get; }

    /// <summary>
    /// Applies provider-specific context (e.g. switches the active tenant) for the duration of the returned
    /// <see cref="IAsyncDisposable"/>, then restores the original context on disposal.
    /// </summary>
    /// <param name="providerName">The name of the provider for which context should be applied.</param>
    /// <param name="providerKey">An optional key that qualifies the context (e.g. a tenant identifier).</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>An <see cref="IAsyncDisposable"/> that reverts the context change when disposed.</returns>
    Task<IAsyncDisposable> HandleContextAsync(
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns the raw string value of <paramref name="feature"/> for the given <paramref name="providerKey"/>, or <see langword="null"/> if not set.</summary>
    /// <param name="feature">The feature definition to look up.</param>
    /// <param name="providerKey">An optional key that qualifies the scope (e.g. tenant or edition identifier).</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The stored string value, or <see langword="null"/> if this provider has no value for the feature.</returns>
    Task<string?> GetOrDefaultAsync(
        FeatureDefinition feature,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns the stored values for all <paramref name="features"/>.</summary>
    /// <remarks>
    /// Must agree with <see cref="GetOrDefaultAsync"/>: a feature resolvable through the single-value read must
    /// resolve identically through the batch, and vice versa. <c>IFeatureManager</c> routes every multi-name read
    /// through this member, so a stubbed implementation silently drops those features from bulk results.
    /// </remarks>
    /// <param name="features">The feature definitions to look up.</param>
    /// <param name="providerKey">An optional key that qualifies the scope (e.g. tenant or edition identifier).</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A list of <see cref="FeatureValue"/> entries; a <see langword="null"/> <c>Value</c> indicates no stored entry.</returns>
    Task<List<FeatureValue>> GetAllAsync(
        FeatureDefinition[] features,
        string? providerKey = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the stored value for <paramref name="feature"/> as seen inside <paramref name="unitOfWork" />'s
    /// transaction.
    /// </summary>
    /// <remarks>
    /// The default is <see cref="GetOrDefaultAsync"/>, which is right for a provider whose values do not live in the
    /// unit's database (definition defaults). A provider that reads that database overrides both this member and
    /// <see cref="GetAllEnlistedAsync"/>, so both see what the unit already wrote.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="feature">The feature definition to look up.</param>
    /// <param name="providerKey">An optional key that qualifies the scope.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The stored value, or <see langword="null"/> if not found.</returns>
    Task<string?> GetOrDefaultEnlistedAsync(
        IUnitOfWork unitOfWork,
        FeatureDefinition feature,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        return GetOrDefaultAsync(feature, providerKey, cancellationToken);
    }

    /// <summary>
    /// Returns the stored values for all <paramref name="features"/> as seen inside <paramref name="unitOfWork" />'s
    /// transaction, so values the unit already wrote are seen.
    /// </summary>
    /// <remarks>
    /// The default is <see cref="GetAllAsync"/>, which is right for a provider whose values do not live in the unit's
    /// database (definition defaults). A provider that reads that database overrides it.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="features">The feature definitions to look up.</param>
    /// <param name="providerKey">An optional key that qualifies the scope.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>A list of <see cref="FeatureValue"/> entries; a <see langword="null"/> <c>Value</c> indicates no stored entry.</returns>
    Task<List<FeatureValue>> GetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        FeatureDefinition[] features,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        return GetAllAsync(features, providerKey, cancellationToken);
    }
}
