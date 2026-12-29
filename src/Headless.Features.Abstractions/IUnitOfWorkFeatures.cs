// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.UnitOfWork;

namespace Headless.Features;

/// <summary>
/// Defines the enlisted feature value writes behind <c>unit.Features</c>: every write of a call runs inside the unit's own
/// transaction, so the unit's rollback discards the change and its commit makes it durable.
/// </summary>
/// <remarks>
/// A singleton registered by <c>AddHeadlessFeatures</c>. It holds no unit: the caller's handle arrives per call, and
/// the call refuses, before any write, a unit that is no longer active, carries no live relational transaction, or
/// targets another database than the configured storage. The value cache is cleared and
/// <see cref="FeatureChangedMessage" /> is published only after the unit commits; a rolled-back unit does neither.
/// Application code reaches it through <c>unit.Features</c> rather than directly.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IUnitOfWorkFeatures : IUnitOfWorkFeature
{
    /// <summary>Writes several feature values for one provider scope inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="values">The feature names and values; a <see langword="null" /> value clears the value.</param>
    /// <param name="providerName">The value provider name, for example <c>"Edition"</c> or <c>"Tenant"</c>.</param>
    /// <param name="providerKey">The provider-specific key, such as a tenant or edition id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="unitOfWork" /> or <paramref name="values" /> is <see langword="null" />.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined, or the provider is not registered or is read-only.</exception>
    /// <exception cref="InvalidOperationException">
    /// The unit cannot host the write, or the target provider requires an active scope key (such as <c>"Edition"</c>
    /// when no edition is active) and <paramref name="providerKey" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task SetAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Saves a group of features read with <see cref="IFeatureManager.GetVersionedAsync" /> inside
    /// <paramref name="unitOfWork" />'s transaction, only while the group still has that version.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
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
    /// <exception cref="InvalidOperationException">
    /// The unit cannot host the write, or the target provider requires an active scope key (such as <c>"Edition"</c>
    /// when no edition is active) and <paramref name="providerKey" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The provider or the configured storage cannot write a versioned group inside a unit of work, or more than one
    /// provider is registered under the name.
    /// </exception>
    Task<string> SetVersionedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes every value stored for one provider scope inside <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKey">The provider-specific key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="unitOfWork" />, <paramref name="providerName" />, or <paramref name="providerKey" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName" /> or <paramref name="providerKey" /> starts or ends with white space, or contains a
    /// NUL character or an unpaired UTF-16 surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task DeleteAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes every value stored under each of <paramref name="providerKeys" /> for <paramref name="providerName" />
    /// inside <paramref name="unitOfWork" />'s transaction, refreshing cache entries and announcing affected keys after
    /// the unit commits.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKeys">The provider-specific keys to delete. An empty collection does nothing.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="unitOfWork" />, <paramref name="providerName" />, or <paramref name="providerKeys" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName" /> is empty or white space, any key in <paramref name="providerKeys" /> is empty,
    /// or a name or key starts or ends with white space, or contains a NUL character or an unpaired UTF-16 surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task DeleteAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Deletes every value whose provider key starts with <paramref name="providerKeyPrefix" /> for
    /// <paramref name="providerName" /> inside <paramref name="unitOfWork" />'s transaction, refreshing cache entries
    /// and announcing affected keys after the unit commits.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerName">The custom composite-key value provider name.</param>
    /// <param name="providerKeyPrefix">The literal provider-key prefix to match.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the delete ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="unitOfWork" />, <paramref name="providerName" />, or <paramref name="providerKeyPrefix" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName" /> or <paramref name="providerKeyPrefix" /> is empty or white space, starts or ends
    /// with white space, or contains a NUL character or an unpaired UTF-16 surrogate.
    /// </exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    /// <exception cref="NotSupportedException">
    /// <paramref name="providerName" /> is a built-in single-identity provider (<c>"Global"</c>, <c>"Tenant"</c>,
    /// <c>"Edition"</c>, or <c>"User"</c>), or the provider or configured storage cannot run prefix deletion inside a
    /// unit of work.
    /// </exception>
    Task DeleteByProviderKeyPrefixAsync(
        IUnitOfWork unitOfWork,
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    );
}
