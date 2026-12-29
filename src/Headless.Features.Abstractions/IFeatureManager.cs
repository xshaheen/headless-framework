// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Features;

/// <summary>Reads and writes feature values across one or more value providers.</summary>
/// <remarks>
/// <para>
/// The value system uses an ordered provider chain: each provider is registered with a priority determined by the
/// order in which it was added. The built-in providers register in the order
/// <c>DefaultValue</c> → <c>Edition</c> → <c>Tenant</c>, so the effective lookup order is reversed:
/// <c>Tenant</c> (highest priority) → <c>Edition</c> → <c>DefaultValue</c> (lowest priority / fallback).
/// A later-registered provider always wins when multiple providers supply a value for the same feature.
/// </para>
/// <para>
/// Feature values are stored as text: a string as it is, and every other type as JSON. The typed <c>GetAsync</c>,
/// <c>SetAndCommitAsync</c>, <c>IsEnabledAsync</c>, and scoped <c>GrantTo</c>/<c>RevokeFrom</c> extensions convert them.
/// </para>
/// </remarks>
public interface IFeatureManager
{
    /// <summary>
    /// Gets the stored text of a feature and the provider that supplied it, for an administration screen. Application code
    /// reads the value with <c>GetAsync(feature)</c> or <c>IsEnabledAsync(feature)</c>.
    /// </summary>
    /// <param name="feature">The feature to read.</param>
    /// <param name="providerName">
    /// The provider to query. When <see langword="null"/>, the value is read from the first provider
    /// that has a value, in registration order.
    /// </param>
    /// <param name="providerKey">
    /// Provider-specific key (e.g., tenant ID). When <see langword="null"/>, each provider uses its own default logic.
    /// </param>
    /// <param name="fallback">
    /// When <see langword="true"/>, continues checking subsequent providers in registration order when the specified provider
    /// has no value. When <see langword="false"/> and <paramref name="providerName"/> is not <see langword="null"/>,
    /// only the specified provider is queried.
    /// </param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>A <see cref="FeatureValue"/> containing the resolved value and the provider that supplied it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature"/> is <see langword="null"/>.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// The feature is not defined, the specified provider is not registered, or the provider is read-only
    /// and <paramref name="fallback"/> is <see langword="false"/>.
    /// </exception>
    Task<FeatureValue> GetValueAsync(
        Feature feature,
        string? providerName = null,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    );

    /// <summary>Gets the effective values of a set of features in one call.</summary>
    /// <param name="features">The features to resolve. Duplicate names resolve once.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>
    /// A dictionary keyed by feature name, resolved through the full provider chain exactly as
    /// <see cref="GetValueAsync"/> resolves one feature with no provider named. A feature that has no value
    /// still appears, with a <see cref="FeatureValue"/> whose <see cref="FeatureValue.Value"/> is
    /// <see langword="null"/>. Names that are not defined are omitted.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="features"/> is <see langword="null"/>.</exception>
    Task<Dictionary<string, FeatureValue>> GetAllAsync(
        IReadOnlyCollection<Feature> features,
        CancellationToken cancellationToken = default
    );

    /// <summary>Gets all feature values for the given provider and key.</summary>
    /// <param name="providerName">The provider to query.</param>
    /// <param name="providerKey">Provider-specific key. When <see langword="null"/>, the provider uses its default logic.</param>
    /// <param name="fallback">When <see langword="true"/>, falls back to subsequent providers for features with no value in <paramref name="providerName"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>A read-only list of <see cref="FeatureValue"/> instances — one per registered feature.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">The specified provider is not registered.</exception>
    Task<IReadOnlyList<FeatureValue>> GetAllAsync(
        string providerName,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    );

    /// <summary>Gets the values of a set of named features for the given provider and key.</summary>
    /// <param name="features">The features to resolve. Duplicate names resolve once.</param>
    /// <param name="providerName">The provider to query.</param>
    /// <param name="providerKey">Provider-specific key. When <see langword="null"/>, the provider uses its default logic.</param>
    /// <param name="fallback">When <see langword="true"/>, falls back to subsequent providers for features with no value in <paramref name="providerName"/>.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>A read-only list of <see cref="FeatureValue"/> instances for the requested features that resolved.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="features"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    Task<IReadOnlyList<FeatureValue>> GetAllAsync(
        IReadOnlyCollection<Feature> features,
        string providerName,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Sets several feature values for the given provider and key and announces them in one
    /// <see cref="FeatureChangedMessage"/>.
    /// </summary>
    /// <param name="values">
    /// The values as stored text, keyed by feature name. Each value is stored as given, also when it equals the inherited value. A
    /// <see langword="null"/> value clears that feature, so the scope inherits again. An empty dictionary writes nothing
    /// and announces nothing.
    /// </param>
    /// <param name="providerName">The provider to write the values to.</param>
    /// <param name="providerKey">Provider-specific key (e.g., tenant ID or edition ID).</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <remarks>
    /// Every name, the provider, and its writability are checked before anything is written, so a rejected batch
    /// changes nothing. The built-in store providers then write the whole batch in one transaction: a failed write
    /// leaves every value as it was, and no announcement goes out. A custom provider that does not override
    /// <c>IFeatureValueProvider.SetAllAsync</c> writes one value at a time and gives no such guarantee.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// A feature in <paramref name="values"/> is not defined, the specified provider is not registered, or the
    /// provider is read-only.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The target provider requires an active scope key (such as <c>"Edition"</c> when no edition is active) and
    /// <paramref name="providerKey"/> is <see langword="null"/>.
    /// </exception>
    Task SetAndCommitAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads a group of features in one provider scope together with the group's version, for an edit form that saves
    /// them back with <see cref="SetVersionedAndCommitAsync"/>.
    /// </summary>
    /// <param name="features">The features of the group. Save back exactly this set.</param>
    /// <param name="providerName">The provider whose scope the form edits, for example <c>"Tenant"</c>.</param>
    /// <param name="providerKey">
    /// The provider-specific key (e.g. a tenant ID). When <see langword="null"/>, the provider resolves its default key,
    /// such as the current tenant.
    /// </param>
    /// <param name="fallback">
    /// When <see langword="true"/>, a feature that this scope does not store shows the value the next provider
    /// supplies (for a tenant, its edition's value). The version never covers those inherited values, so a form that
    /// saves an inherited value back unchanged stores it as an override, even after the inherited value changed,
    /// without a version mismatch. Leave it <see langword="false"/> for an edit form, or send back only the values the
    /// user changed.
    /// </param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>
    /// One <see cref="FeatureValue"/> per requested name, in no particular order, read from storage rather than the
    /// cache, and the group's version.
    /// </returns>
    /// <remarks>
    /// The version represents the current stored rows, not write history. An unchanged save preserves it. A return to
    /// the absent representation can reuse it. With fallback disabled, the default, it serves as a scope-local HTTP <c>ETag</c>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="features"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="features"/> is empty.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// A feature is not defined or does not allow the provider, or the provider is not registered or is read-only.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The provider's storage cannot version its values, or more than one provider is registered under the name.
    /// </exception>
    Task<VersionedFeatureValues> GetVersionedAsync(
        IReadOnlyCollection<Feature> features,
        string providerName,
        string? providerKey = null,
        bool fallback = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Saves a group of features read with <see cref="GetVersionedAsync"/> only while its stored representation
    /// still matches that version in the same scope.
    /// </summary>
    /// <param name="values">
    /// The new values keyed by feature name, for exactly the names the version was read for. Each value is stored as
    /// given, also when it equals the inherited value. A <see langword="null"/> value clears that feature.
    /// </param>
    /// <param name="providerName">The provider that will store the values.</param>
    /// <param name="providerKey">The provider-specific key, as passed to <see cref="GetVersionedAsync"/>.</param>
    /// <param name="expectedVersion">The <see cref="VersionedFeatureValues.Version"/> the caller read.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <remarks>
    /// The check and the write run in one transaction that locks the provider and key against every other write. Of two
    /// saves that change the same group from one version, at most one succeeds. An unchanged save writes nothing and
    /// preserves the token. A successful save announces one <see cref="FeatureChangedMessage"/>. The returned token is
    /// computed inside the transaction.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="values"/> is empty, or <paramref name="expectedVersion"/> is empty or white space.</exception>
    /// <exception cref="Headless.Primitives.VersionMismatchException">
    /// The group changed after <paramref name="expectedVersion"/> was read (subclass of <see cref="Headless.Primitives.ConflictException"/>
    /// with error code <c>g:feature_version_mismatch</c>, also raised when the names differ from the ones read). The
    /// Headless API exception handler maps this to 412 (<c>g:precondition_failed</c>) when the endpoint accepted an
    /// <c>If-Match</c> tag, and to 409 otherwise.
    /// </exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// A feature is not defined or does not allow the provider, or the provider is not registered or is read-only.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The target provider requires an active scope key (such as <c>"Edition"</c> when no edition is active) and
    /// <paramref name="providerKey"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The provider's storage cannot version its values, or more than one provider is registered under the name.
    /// </exception>
    Task<string> SetVersionedAndCommitAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    );

    /// <summary>Deletes all feature values for the given provider and key.</summary>
    /// <remarks>
    /// Every writable provider registered under <paramref name="providerName"/> deletes its own values. A read-only
    /// provider deletes nothing. For a name no provider is registered under, the values left in the feature store are
    /// deleted, so an application can clean up after a provider it retired.
    /// </remarks>
    /// <param name="providerName">The provider whose values should be deleted.</param>
    /// <param name="providerKey">
    /// The provider-specific key identifying the scope to clear (e.g., a tenant ID). It never defaults to the ambient
    /// tenant or edition.
    /// </param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="providerKey"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName"/> or <paramref name="providerKey"/> starts or ends with white space, or contains a
    /// NUL character or an unpaired UTF-16 surrogate.
    /// </exception>
    Task DeleteAndCommitAsync(string providerName, string providerKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes all feature values stored under each of <paramref name="providerKeys"/> for
    /// <paramref name="providerName"/> in one operation, refreshing their cache entries and announcing each affected
    /// key.
    /// </summary>
    /// <remarks>
    /// Every writable provider registered under <paramref name="providerName"/> deletes its own values. A read-only
    /// provider deletes nothing. For a name no provider is registered under, the values left in the feature store are
    /// deleted, so an application can clean up after a provider it retired.
    /// </remarks>
    /// <param name="providerName">The provider whose values should be deleted.</param>
    /// <param name="providerKeys">The provider-specific keys to delete. An empty collection does nothing.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> or <paramref name="providerKeys"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName"/> is empty or white space, any key in <paramref name="providerKeys"/> is empty,
    /// or a name or key starts or ends with white space, or contains a NUL character or an unpaired UTF-16 surrogate.
    /// </exception>
    Task DeleteAndCommitAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes all feature values whose provider key starts with <paramref name="providerKeyPrefix"/> for
    /// <paramref name="providerName"/>, refreshing their cache entries and announcing each affected key. Intended for
    /// custom composite-key providers such as <c>"{tenantId}:{workspaceId}:{userId}"</c>.
    /// </summary>
    /// <remarks>
    /// Feature value tables carry no separate tenant column, so prefix deletion is refused unconditionally for the
    /// built-in single-identity providers (<c>"Global"</c>, <c>"Tenant"</c>, <c>"Edition"</c>, and <c>"User"</c>) to
    /// prevent cross-scope prefix collisions. Custom composite-key providers deriving from
    /// <c>StoreFeatureValueProvider</c> can enforce tenant-prefix boundaries through its prefix-validation hook.
    /// </remarks>
    /// <param name="providerName">The custom composite-key provider whose values should be deleted.</param>
    /// <param name="providerKeyPrefix">
    /// The literal provider-key prefix to match. SQL <c>LIKE</c> wildcard characters (<c>%</c>, <c>_</c>, <c>[</c>,
    /// <c>\</c>) are matched literally. Must not be empty or white space.
    /// </param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> or <paramref name="providerKeyPrefix"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName"/> or <paramref name="providerKeyPrefix"/> is empty or white space, starts or ends
    /// with white space, or contains a NUL character or an unpaired UTF-16 surrogate.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="providerName"/> is a built-in single-identity provider (<c>"Global"</c>, <c>"Tenant"</c>,
    /// <c>"Edition"</c>, or <c>"User"</c>), or the provider or configured storage does not support prefix deletion.
    /// </exception>
    Task DeleteByProviderKeyPrefixAndCommitAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    );
}
