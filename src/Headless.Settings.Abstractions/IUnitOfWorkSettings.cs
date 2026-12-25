// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.UnitOfWork;

namespace Headless.Settings;

/// <summary>
/// Defines the enlisted setting writes behind <c>unit.Settings</c>: every read and write of a call, the inherited
/// fallback comparison included, runs inside the unit's own transaction, so the unit's rollback discards the change and
/// its commit makes it durable.
/// </summary>
/// <remarks>
/// A singleton registered by <c>AddHeadlessSettings</c>. It holds no unit: the caller's handle arrives per call, and
/// the call refuses, before any write, a unit that is no longer active, carries no live relational transaction, or
/// targets another database than the configured storage. The value cache is cleared and
/// <see cref="SettingChangedMessage" /> is published only after the unit commits; a rolled-back unit does neither.
/// Application code reaches it through <c>unit.Settings</c> rather than directly.
/// </remarks>
[PublicAPI]
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IUnitOfWorkSettings : IUnitOfWorkFeature
{
    /// <summary>Writes several setting values for one provider scope inside <paramref name="unitOfWork" />'s transaction.</summary>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="values">The setting names and values; a <see langword="null" /> value clears the setting.</param>
    /// <param name="providerName">The value provider name, for example <c>"Global"</c>, <c>"Tenant"</c>, or <c>"User"</c>.</param>
    /// <param name="providerKey">The provider-specific key, such as a tenant or user id.</param>
    /// <param name="forceToSet">
    /// <see langword="true" /> to store a value even when it equals the inherited fallback value.
    /// </param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="unitOfWork" /> or <paramref name="values" /> is <see langword="null" />.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">A setting is not defined, or the provider is not registered or is read-only.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    Task SetAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        bool forceToSet = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Saves a group of settings read with <see cref="ISettingManager.GetVersionedAsync" /> inside
    /// <paramref name="unitOfWork" />'s transaction, only while the group still has that version.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the write.</param>
    /// <param name="values">
    /// The new values keyed by setting name, for exactly the names the version was read for. A <see langword="null" />
    /// value clears that setting.
    /// </param>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKey">The provider-specific key, as passed to <see cref="ISettingManager.GetVersionedAsync" />.</param>
    /// <param name="expectedVersion">The <see cref="VersionedSettingValues.Version" /> the caller read.</param>
    /// <param name="forceToSet">
    /// <see langword="true" /> to store a value even when it equals the inherited fallback value.
    /// </param>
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
    /// <exception cref="Headless.Primitives.ConflictException">A setting is not defined, or the provider is not registered or is read-only.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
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
        bool forceToSet = false,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException(
            $"'{GetType().Name}' cannot write a versioned group inside a unit of work. Implement SetVersionedAsync."
        );
    }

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
}
