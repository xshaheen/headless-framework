// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.UnitOfWork;

namespace Headless.Settings;

/// <summary>Provides read and write access to setting values from a named source.</summary>
/// <remarks>
/// The write and delete members are required, because <see cref="ISettingManager"/> routes every one of them to the
/// providers that own the name. A provider whose writes can run inside a unit of work also implements
/// <see cref="IEnlistableSettingValueProvider"/>.
/// </remarks>
public interface ISettingValueProvider : ISettingValueReadProvider
{
    /// <summary>Persists <paramref name="value"/> for <paramref name="setting"/> scoped to <paramref name="providerKey"/>.</summary>
    /// <param name="setting">The setting definition to update.</param>
    /// <param name="value">The new value to store.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    Task SetAsync(
        SettingDefinition setting,
        string value,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>Removes the stored value for <paramref name="setting"/> scoped to <paramref name="providerKey"/>.</summary>
    /// <param name="setting">The setting definition to clear.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    Task ClearAsync(SettingDefinition setting, string? providerKey, CancellationToken cancellationToken = default);

    /// <summary>Deletes every value this provider stores under <paramref name="providerKey"/> as one operation.</summary>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The names whose values were deleted; empty when the scope stored none.</returns>
    Task<IReadOnlyList<string>> DeleteAllAsync(string? providerKey, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes every value this provider stores under each of <paramref name="providerKeys"/> as one operation.
    /// </summary>
    /// <remarks>
    /// The default implementation calls <see cref="DeleteAllAsync(string?, CancellationToken)"/> once per distinct key;
    /// override it when the backing source can apply the batch in one operation, as
    /// <see cref="StoreSettingValueProvider"/> does.
    /// </remarks>
    /// <param name="providerKeys">The provider-specific scope keys to delete.</param>
    /// <param name="cancellationToken">The abort token.</param>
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
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The deleted names per provider key; empty when no key matched.</returns>
    /// <exception cref="NotSupportedException">This provider does not support prefix deletion.</exception>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> DeleteByProviderKeyPrefixAsync(
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        throw new NotSupportedException(
            $"The setting value provider '{Name}' cannot delete values by provider key prefix. Derive it from "
                + $"{nameof(StoreSettingValueProvider)}, or implement {nameof(DeleteByProviderKeyPrefixAsync)}."
        );
    }

    /// <summary>Stores or clears several values scoped to <paramref name="providerKey"/> as one write.</summary>
    /// <remarks>
    /// <c>ISettingManager</c> routes every write through this member. The default implementation calls
    /// <see cref="SetAsync"/> and <see cref="ClearAsync"/> once per entry, so a failure part-way leaves the earlier
    /// entries written; override it when the backing source can apply the whole batch atomically, as
    /// <see cref="StoreSettingValueProvider"/> does.
    /// </remarks>
    /// <param name="values">The values to write, each paired with its definition. A <see langword="null"/> value clears the setting.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    async Task SetAllAsync(
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        foreach (var (setting, value) in values)
        {
            if (value is null)
            {
                await ClearAsync(setting, providerKey, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await SetAsync(setting, value, providerKey, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Reads the values this provider stores for <paramref name="settings"/> under <paramref name="providerKey"/>, with
    /// the version of that group.
    /// </summary>
    /// <param name="settings">The setting definitions of the group.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>One entry per setting, holding the stored value or <see langword="null"/>, and the version.</returns>
    /// <exception cref="NotSupportedException">This provider cannot version its values.</exception>
    Task<VersionedSettingValues> GetAllVersionedAsync(
        IReadOnlyList<SettingDefinition> settings,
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
    /// <param name="values">The setting definitions and the values to store; the same group the version was read for.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="expectedVersion">The version <see cref="GetAllVersionedAsync"/> returned.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="System.Data.DBConcurrencyException">The group changed after the version was read.</exception>
    /// <exception cref="NotSupportedException">This provider cannot version its values.</exception>
    Task<string> SetAllVersionedAsync(
        IReadOnlyList<KeyValuePair<SettingDefinition, string?>> values,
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
            $"The setting value provider '{Name}' cannot read or write a versioned group. Derive it from "
                + "StoreSettingValueProvider, or implement GetAllVersionedAsync and SetAllVersionedAsync."
        );
    }
}

/// <summary>Read-only contract for a named source of setting values (e.g. database, configuration, defaults).</summary>
public interface ISettingValueReadProvider
{
    /// <summary>Gets the unique name of this provider.</summary>
    string Name { get; }

    /// <summary>
    /// Gets the level whose values this provider holds. A read of a setting skips the provider when its level is narrower
    /// than the setting's <see cref="SettingDefinition.Scope"/>, and a write through it is refused.
    /// </summary>
    /// <remarks>
    /// A source every caller shares, such as a configuration file, is <see cref="SettingScope.Global"/>. A custom level
    /// takes the level of whoever it varies by: a value for each region of a tenant is <see cref="SettingScope.Tenant"/>.
    /// </remarks>
    SettingScope Scope { get; }

    /// <summary>
    /// Whether values this provider returns for encrypted definitions are ciphertext produced by the
    /// manager's encryption pipeline. The manager encrypts before every provider write, so writable
    /// providers default to <see langword="true"/> while read-only sources that surface plaintext the
    /// manager never wrote (configuration, definition defaults) default to <see langword="false"/>.
    /// Override to <see langword="false"/> only for a writable provider whose values bypass the manager's
    /// encryption pipeline.
    /// </summary>
    bool StoresEncryptedValues => this is ISettingValueProvider;

    /// <summary>Returns the stored value for <paramref name="setting"/>, or <see langword="null"/> if none is set.</summary>
    /// <param name="setting">The setting definition to look up.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier). Provider implementations determine how this is used.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The stored value, or <see langword="null"/> if not found.</returns>
    Task<string?> GetOrDefaultAsync(
        SettingDefinition setting,
        string? providerKey = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns the stored values for all <paramref name="settings"/>.</summary>
    /// <remarks>
    /// Must agree with <see cref="GetOrDefaultAsync"/>: a setting resolvable through the single-value read must
    /// resolve identically through the batch, and vice versa. <c>ISettingManager</c> routes by-provider bulk reads
    /// through this member, so a stubbed implementation silently drops those settings from bulk results.
    /// </remarks>
    /// <param name="settings">The setting definitions to look up.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>A list of <see cref="SettingValue"/> entries; a <see langword="null"/> <c>Value</c> indicates no stored entry.</returns>
    Task<List<SettingValue>> GetAllAsync(
        SettingDefinition[] settings,
        string? providerKey = null,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Returns the stored value for <paramref name="setting"/> as seen inside <paramref name="unitOfWork" />'s
    /// transaction.
    /// </summary>
    /// <remarks>
    /// The default is <see cref="GetOrDefaultAsync"/>, which is right for a provider whose values do not live in the
    /// unit's database (configuration, definition defaults). A provider that reads that database overrides both this
    /// member and <see cref="GetAllEnlistedAsync"/>, so both see what the unit already wrote.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="setting">The setting definition to look up.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>The stored value, or <see langword="null"/> if not found.</returns>
    Task<string?> GetOrDefaultEnlistedAsync(
        IUnitOfWork unitOfWork,
        SettingDefinition setting,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        return GetOrDefaultAsync(setting, providerKey, cancellationToken);
    }

    /// <summary>
    /// Returns the stored values for all <paramref name="settings"/> as seen inside <paramref name="unitOfWork" />'s
    /// transaction, so values the unit already wrote are seen.
    /// </summary>
    /// <remarks>
    /// The default is <see cref="GetAllAsync"/>, which is right for a provider whose values do not live in the unit's
    /// database (configuration, definition defaults). A provider that reads that database overrides it.
    /// </remarks>
    /// <param name="unitOfWork">The unit whose transaction runs the read.</param>
    /// <param name="settings">The setting definitions to look up.</param>
    /// <param name="providerKey">Optional scoping key (e.g. tenant or user identifier).</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>A list of <see cref="SettingValue"/> entries; a <see langword="null"/> <c>Value</c> indicates no stored entry.</returns>
    Task<List<SettingValue>> GetAllEnlistedAsync(
        IUnitOfWork unitOfWork,
        SettingDefinition[] settings,
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        return GetAllAsync(settings, providerKey, cancellationToken);
    }
}
