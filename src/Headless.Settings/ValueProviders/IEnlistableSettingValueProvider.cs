// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Settings;

/// <summary>
/// Optional capability of an <see cref="ISettingValueProvider" />: its writes can also run inside a caller's unit of
/// work. A provider that does not implement it keeps working, and <c>unit.Settings</c> refuses it with
/// <see cref="NotSupportedException" />.
/// </summary>
/// <remarks>
/// Each member does what its <see cref="ISettingValueProvider" /> counterpart does, on the unit's own transaction, so the
/// unit's outcome alone decides whether the write happened. <see cref="StoreSettingValueProvider" /> implements it.
/// <see cref="SetAllVersionedEnlistedAsync" /> defaults to throwing <see cref="NotSupportedException" />, like the
/// versioned members of <see cref="ISettingValueProvider" />.
/// </remarks>
public interface IEnlistableSettingValueProvider : ISettingValueProvider
{
    /// <summary>
    /// Persists <paramref name="values"/> scoped to <paramref name="providerKey"/> inside
    /// <paramref name="unitOfWork" />'s transaction; a <see langword="null"/> value clears the setting.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="values">The setting definitions and the values to store.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="InvalidOperationException">The unit cannot host the writes.</exception>
    Task SetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Deletes every value this provider stores under <paramref name="providerKey"/> inside
    /// <paramref name="unitOfWork" />'s transaction.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the delete.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The names whose values were deleted; empty when the scope stored none.</returns>
    /// <exception cref="InvalidOperationException">The unit cannot host the delete.</exception>
    Task<IReadOnlyList<string>> DeleteAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        string? providerKey,
        CancellationToken cancellationToken
    );

    /// <summary>
    /// Persists <paramref name="values"/> like <see cref="SetAllEnlistedAsync"/>, but only while their group still has
    /// <paramref name="expectedVersion"/>.
    /// </summary>
    /// <param name="unitOfWork">The unit whose transaction holds the writes.</param>
    /// <param name="values">The setting definitions and the values to store; the same group the version was read for.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="expectedVersion">The version <see cref="ISettingValueProvider.GetAllVersionedAsync"/> returned.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The group's version after the write, computed inside the unit's transaction.</returns>
    /// <exception cref="System.Data.DBConcurrencyException">The group changed after the version was read.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the writes.</exception>
    /// <exception cref="NotSupportedException">This provider cannot write a versioned group inside a unit of work.</exception>
    Task<string> SetAllVersionedEnlistedAsync(
        IUnitOfWork unitOfWork,
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException(
            $"The setting value provider '{Name}' cannot write a versioned group inside a unit of work. Derive it from "
                + "StoreSettingValueProvider, or implement SetAllVersionedEnlistedAsync."
        );
    }
}
