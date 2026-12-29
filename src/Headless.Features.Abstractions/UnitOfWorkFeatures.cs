// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Serializer;
using Headless.UnitOfWork;

namespace Headless.Features;

/// <summary>
/// Provides one unit-of-work handle bound to feature value writes, returned by <c>unit.Features</c>. A value written or
/// deleted through it is kept only when that unit commits.
/// </summary>
/// <remarks>
/// One binding per unit, created on the first read of <c>unit.Features</c> and kept as unit-local state; it owns
/// nothing to dispose. The value cache is cleared and <see cref="FeatureChangedMessage" /> is published after the unit
/// commits, never at write time. The injected <see cref="IFeatureManager" /> stays autonomous: its writes never join a
/// unit.
/// </remarks>
public sealed class UnitOfWorkFeatures
{
    private readonly IUnitOfWorkFeatures _features;
    private readonly IUnitOfWork _unitOfWork;

    internal UnitOfWorkFeatures(IUnitOfWorkFeatures features, IUnitOfWork unitOfWork)
    {
        _features = features;
        _unitOfWork = unitOfWork;
    }

    /// <summary>Writes one feature value inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="feature">The feature to write.</param>
    /// <param name="value">The value; <see langword="null" /> clears the value for the scope.</param>
    /// <param name="providerName">The value provider name, for example <c>"Edition"</c> or <c>"Tenant"</c>.</param>
    /// <param name="providerKey">The provider-specific key, such as a tenant or edition id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature" /> is <see langword="null" />.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined, or the provider is not registered or is read-only.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task SetAsync<T>(
        Feature<T> feature,
        T value,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(feature);

        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [feature.Name] = StoredValueText.Write(value, StorageJson.For(_features)),
        };

        return _features.SetAsync(_unitOfWork, values, providerName, providerKey, cancellationToken);
    }

    /// <summary>Removes the value one provider stores, inside the bound unit's transaction.</summary>
    /// <param name="feature">The feature to clear.</param>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKey">The provider-specific key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    public Task UnsetAsync(
        Feature feature,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(feature);

        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [feature.Name] = null };

        return _features.SetAsync(_unitOfWork, values, providerName, providerKey, cancellationToken);
    }

    /// <summary>Writes several feature values for one provider scope inside the bound unit's transaction.</summary>
    /// <param name="values">The feature names and their stored text; a <see langword="null" /> value clears the value.</param>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKey">The provider-specific key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined, or the provider is not registered or is read-only.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task SetAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return _features.SetAsync(_unitOfWork, values, providerName, providerKey, cancellationToken);
    }

    /// <summary>
    /// Saves a group of features read with <see cref="IFeatureManager.GetVersionedAsync" /> inside the bound unit's
    /// transaction, only while the group still has that version.
    /// </summary>
    /// <param name="values">
    /// The new values keyed by feature name, for exactly the names the version was read for. A <see langword="null" />
    /// value clears that feature.
    /// </param>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKey">The provider-specific key, as passed to <see cref="IFeatureManager.GetVersionedAsync" />.</param>
    /// <param name="expectedVersion">The <see cref="VersionedFeatureValues.Version" /> the caller read.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The group's version after the write. It is current only once the unit commits.</returns>
    /// <remarks>
    /// The save works at any isolation level. No other transaction can change the group until the unit ends, so of two
    /// saves from one version, the second waits for the first and then fails, unless the first rolled back or changed
    /// nothing. The save is not retried.
    /// </remarks>
    /// <exception cref="ArgumentNullException">A required argument is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException"><paramref name="values" /> is empty, or <paramref name="expectedVersion" /> is empty or white space.</exception>
    /// <exception cref="Headless.Primitives.VersionMismatchException">
    /// The group changed after <paramref name="expectedVersion" /> was read, or the save lost to a concurrent write. Roll
    /// the unit back: the database may already have ended its transaction.
    /// </exception>
    /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined, or the provider is not registered or is read-only.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">
    /// The provider or the configured storage cannot write a versioned group inside a unit of work, or more than one
    /// provider is registered under the name.
    /// </exception>
    public Task<string> SetVersionedAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        return _features.SetVersionedAsync(
            _unitOfWork,
            values,
            providerName,
            providerKey,
            expectedVersion,
            cancellationToken
        );
    }

    /// <summary>Writes a feature value for a tenant inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="feature">The feature to write.</param>
    /// <param name="value">The value; <see langword="null" /> clears the tenant's value.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature" /> or <paramref name="tenantId" /> is <see langword="null" />.</exception>
    public Task SetForTenantAsync<T>(
        Feature<T> feature,
        T value,
        string tenantId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(tenantId);

        return SetAsync(feature, value, FeatureValueProviderNames.Tenant, tenantId, cancellationToken);
    }

    /// <summary>Removes the value stored for a tenant inside the bound unit's transaction, so it inherits again.</summary>
    /// <param name="feature">The feature to clear.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature" /> or <paramref name="tenantId" /> is <see langword="null" />.</exception>
    public Task UnsetForTenantAsync(Feature feature, string tenantId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(tenantId);

        return UnsetAsync(feature, FeatureValueProviderNames.Tenant, tenantId, cancellationToken);
    }

    /// <summary>Writes several feature values for a tenant inside the bound unit's transaction, as one batch.</summary>
    /// <param name="values">The feature names and their stored text; a <see langword="null" /> value clears the value.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="values" /> or <paramref name="tenantId" /> is <see langword="null" />.</exception>
    public Task SetAllForTenantAsync(
        IReadOnlyDictionary<string, string?> values,
        string tenantId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(tenantId);

        return SetAsync(values, FeatureValueProviderNames.Tenant, tenantId, cancellationToken);
    }

    /// <summary>Enables a feature for a tenant inside the bound unit's transaction, storing <c>"true"</c>.</summary>
    /// <param name="feature">The feature to change.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature" /> or <paramref name="tenantId" /> is <see langword="null" />.</exception>
    public Task GrantToTenantAsync(
        Feature<bool> feature,
        string tenantId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(tenantId);

        return SetAsync(feature, value: true, FeatureValueProviderNames.Tenant, tenantId, cancellationToken);
    }

    /// <summary>
    /// Enables several features for a tenant inside the bound unit's transaction, storing <c>"true"</c> for each.
    /// </summary>
    /// <param name="features">The features to change. Duplicate names fold into one entry.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="features" />, any element of it, or <paramref name="tenantId" /> is <see langword="null" />.</exception>
    public Task GrantToTenantAsync(
        IReadOnlyCollection<Feature<bool>> features,
        string tenantId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(tenantId);

        return SetAsync(
            FeatureManagerExtensions.ToStoredValues(features, isGranted: true),
            FeatureValueProviderNames.Tenant,
            tenantId,
            cancellationToken
        );
    }

    /// <summary>Disables a feature for a tenant inside the bound unit's transaction, storing <c>"false"</c>.</summary>
    /// <param name="feature">The feature to change.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature" /> or <paramref name="tenantId" /> is <see langword="null" />.</exception>
    public Task RevokeFromTenantAsync(
        Feature<bool> feature,
        string tenantId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(tenantId);

        return SetAsync(feature, value: false, FeatureValueProviderNames.Tenant, tenantId, cancellationToken);
    }

    /// <summary>
    /// Disables several features for a tenant inside the bound unit's transaction, storing <c>"false"</c> for each.
    /// </summary>
    /// <param name="features">The features to change. Duplicate names fold into one entry.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="features" />, any element of it, or <paramref name="tenantId" /> is <see langword="null" />.</exception>
    public Task RevokeFromTenantAsync(
        IReadOnlyCollection<Feature<bool>> features,
        string tenantId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(tenantId);

        return SetAsync(
            FeatureManagerExtensions.ToStoredValues(features, isGranted: false),
            FeatureValueProviderNames.Tenant,
            tenantId,
            cancellationToken
        );
    }

    /// <summary>Deletes every value stored for a tenant inside the bound unit's transaction.</summary>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="tenantId" /> is <see langword="null" />.</exception>
    public Task DeleteForTenantAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(tenantId);

        return DeleteAsync(FeatureValueProviderNames.Tenant, tenantId, cancellationToken);
    }

    /// <summary>Writes a feature value for an edition inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="feature">The feature to write.</param>
    /// <param name="value">The value; <see langword="null" /> clears the edition's value.</param>
    /// <param name="editionId">The edition id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature" /> or <paramref name="editionId" /> is <see langword="null" />.</exception>
    public Task SetForEditionAsync<T>(
        Feature<T> feature,
        T value,
        string editionId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(editionId);

        return SetAsync(feature, value, FeatureValueProviderNames.Edition, editionId, cancellationToken);
    }

    /// <summary>Removes the value stored for an edition inside the bound unit's transaction, so it inherits again.</summary>
    /// <param name="feature">The feature to clear.</param>
    /// <param name="editionId">The edition id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature" /> or <paramref name="editionId" /> is <see langword="null" />.</exception>
    public Task UnsetForEditionAsync(Feature feature, string editionId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(editionId);

        return UnsetAsync(feature, FeatureValueProviderNames.Edition, editionId, cancellationToken);
    }

    /// <summary>Writes several feature values for an edition inside the bound unit's transaction, as one batch.</summary>
    /// <param name="values">The feature names and their stored text; a <see langword="null" /> value clears the value.</param>
    /// <param name="editionId">The edition id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="values" /> or <paramref name="editionId" /> is <see langword="null" />.</exception>
    public Task SetAllForEditionAsync(
        IReadOnlyDictionary<string, string?> values,
        string editionId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(editionId);

        return SetAsync(values, FeatureValueProviderNames.Edition, editionId, cancellationToken);
    }

    /// <summary>Enables a feature for an edition inside the bound unit's transaction, storing <c>"true"</c>.</summary>
    /// <param name="feature">The feature to change.</param>
    /// <param name="editionId">The edition id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature" /> or <paramref name="editionId" /> is <see langword="null" />.</exception>
    public Task GrantToEditionAsync(
        Feature<bool> feature,
        string editionId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(editionId);

        return SetAsync(feature, value: true, FeatureValueProviderNames.Edition, editionId, cancellationToken);
    }

    /// <summary>
    /// Enables several features for an edition inside the bound unit's transaction, storing <c>"true"</c> for each.
    /// </summary>
    /// <param name="features">The features to change. Duplicate names fold into one entry.</param>
    /// <param name="editionId">The edition id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="features" />, any element of it, or <paramref name="editionId" /> is <see langword="null" />.</exception>
    public Task GrantToEditionAsync(
        IReadOnlyCollection<Feature<bool>> features,
        string editionId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(editionId);

        return SetAsync(
            FeatureManagerExtensions.ToStoredValues(features, isGranted: true),
            FeatureValueProviderNames.Edition,
            editionId,
            cancellationToken
        );
    }

    /// <summary>Disables a feature for an edition inside the bound unit's transaction, storing <c>"false"</c>.</summary>
    /// <param name="feature">The feature to change.</param>
    /// <param name="editionId">The edition id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature" /> or <paramref name="editionId" /> is <see langword="null" />.</exception>
    public Task RevokeFromEditionAsync(
        Feature<bool> feature,
        string editionId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(editionId);

        return SetAsync(feature, value: false, FeatureValueProviderNames.Edition, editionId, cancellationToken);
    }

    /// <summary>
    /// Disables several features for an edition inside the bound unit's transaction, storing <c>"false"</c> for each.
    /// </summary>
    /// <param name="features">The features to change. Duplicate names fold into one entry.</param>
    /// <param name="editionId">The edition id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="features" />, any element of it, or <paramref name="editionId" /> is <see langword="null" />.</exception>
    public Task RevokeFromEditionAsync(
        IReadOnlyCollection<Feature<bool>> features,
        string editionId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(editionId);

        return SetAsync(
            FeatureManagerExtensions.ToStoredValues(features, isGranted: false),
            FeatureValueProviderNames.Edition,
            editionId,
            cancellationToken
        );
    }

    /// <summary>Deletes every value stored for an edition inside the bound unit's transaction.</summary>
    /// <param name="editionId">The edition id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="editionId" /> is <see langword="null" />.</exception>
    public Task DeleteForEditionAsync(string editionId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(editionId);

        return DeleteAsync(FeatureValueProviderNames.Edition, editionId, cancellationToken);
    }

    /// <summary>Deletes every value stored for one provider scope inside the bound unit's transaction.</summary>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKey">The provider-specific key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="providerName" /> or <paramref name="providerKey" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName" /> or <paramref name="providerKey" /> starts or ends with white space, or contains a
    /// NUL character or an unpaired UTF-16 surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">A writable provider or the configured storage cannot write inside a unit of work.</exception>
    public Task DeleteAsync(string providerName, string providerKey, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(providerKey);

        return _features.DeleteAsync(_unitOfWork, providerName, providerKey, cancellationToken);
    }

    /// <summary>
    /// Deletes every value stored under each of <paramref name="providerKeys" /> inside the bound unit's transaction.
    /// </summary>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKeys">The provider-specific keys to delete. An empty collection does nothing.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="providerName" /> or <paramref name="providerKeys" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName" /> is empty or white space, any key in <paramref name="providerKeys" /> is empty,
    /// or a name or key starts or ends with white space, or contains a NUL character or an unpaired UTF-16 surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">A writable provider or the configured storage cannot write inside a unit of work.</exception>
    public Task DeleteAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(providerKeys);

        return _features.DeleteAsync(_unitOfWork, providerName, providerKeys, cancellationToken);
    }

    /// <summary>
    /// Deletes every value whose provider key starts with <paramref name="providerKeyPrefix" /> inside the bound unit's
    /// transaction.
    /// </summary>
    /// <param name="providerName">The custom composite-key value provider name.</param>
    /// <param name="providerKeyPrefix">The literal provider-key prefix to match.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="providerName" /> or <paramref name="providerKeyPrefix" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName" /> or <paramref name="providerKeyPrefix" /> is empty or white space, starts or ends
    /// with white space, or contains a NUL character or an unpaired UTF-16 surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="providerName" /> is a built-in single-identity provider (<c>"Global"</c>, <c>"Tenant"</c>,
    /// <c>"Edition"</c>, or <c>"User"</c>), or a writable provider or configured storage cannot run prefix deletion
    /// inside a unit of work.
    /// </exception>
    public Task DeleteByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(providerKeyPrefix);

        return _features.DeleteByProviderKeyPrefixAsync(
            _unitOfWork,
            providerName,
            providerKeyPrefix,
            cancellationToken
        );
    }
}
