// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Serializer;
using Headless.UnitOfWork;

namespace Headless.Settings;

/// <summary>
/// Provides one unit-of-work handle bound to setting writes, returned by <c>unit.Settings</c>. A value written or
/// deleted through it is kept only when that unit commits.
/// </summary>
/// <remarks>
/// One binding per unit, created on the first read of <c>unit.Settings</c> and kept as unit-local state; it owns
/// nothing to dispose. The value cache is cleared and <see cref="SettingChangedMessage" /> is published after the unit
/// commits, never at write time. The injected <see cref="ISettingManager" /> stays autonomous: its writes never join a
/// unit.
/// </remarks>
public sealed class UnitOfWorkSettings
{
    private readonly IUnitOfWorkSettings _settings;
    private readonly IUnitOfWork _unitOfWork;

    internal UnitOfWorkSettings(IUnitOfWorkSettings settings, IUnitOfWork unitOfWork)
    {
        _settings = settings;
        _unitOfWork = unitOfWork;
    }

    /// <summary>Writes one setting value inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="setting">The setting to write.</param>
    /// <param name="value">The value; <see langword="null" /> clears the setting for the scope.</param>
    /// <param name="providerName">The value provider name, for example <c>"Global"</c>, <c>"Tenant"</c>, or <c>"User"</c>.</param>
    /// <param name="providerKey">The provider-specific key, such as a tenant or user id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="setting" /> is <see langword="null" />.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">The setting is not defined or does not allow a value at the provider's level, or the provider is not registered or is read-only.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task SetAsync<T>(
        Setting<T> setting,
        T value,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(setting);

        var values = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [setting.Name] = StoredValueText.Write(value, StorageJson.For(_settings)),
        };

        return _settings.SetAsync(_unitOfWork, values, providerName, providerKey, cancellationToken);
    }

    /// <summary>
    /// Removes the value one provider stores, inside the bound unit's transaction. It also removes a value at a level the
    /// setting no longer allows.
    /// </summary>
    /// <param name="setting">The setting to clear.</param>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKey">The provider-specific key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="setting" /> is <see langword="null" />.</exception>
    public Task UnsetAsync(
        Setting setting,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(setting);

        var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [setting.Name] = null };

        return _settings.SetAsync(_unitOfWork, values, providerName, providerKey, cancellationToken);
    }

    /// <summary>Writes several setting values for one provider scope inside the bound unit's transaction.</summary>
    /// <param name="values">The setting names and their stored text; a <see langword="null" /> value clears the setting.</param>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKey">The provider-specific key.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="Headless.Primitives.ConflictException">A setting is not defined, or the provider is not registered or is read-only.</exception>
    /// <exception cref="InvalidOperationException">The unit cannot host the write.</exception>
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task SetAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    )
    {
        return _settings.SetAsync(_unitOfWork, values, providerName, providerKey, cancellationToken);
    }

    /// <summary>
    /// Saves a group of settings read with <see cref="ISettingManager.GetVersionedAsync" /> inside the bound unit's
    /// transaction, only while the group still has that version.
    /// </summary>
    /// <param name="values">
    /// The new values keyed by setting name, for exactly the names the version was read for. A <see langword="null" />
    /// value clears that setting.
    /// </param>
    /// <param name="providerName">The value provider name.</param>
    /// <param name="providerKey">The provider-specific key, as passed to <see cref="ISettingManager.GetVersionedAsync" />.</param>
    /// <param name="expectedVersion">The <see cref="VersionedSettingValues.Version" /> the caller read.</param>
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
    public Task<string> SetVersionedAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        string expectedVersion,
        CancellationToken cancellationToken = default
    )
    {
        return _settings.SetVersionedAsync(
            _unitOfWork,
            values,
            providerName,
            providerKey,
            expectedVersion,
            cancellationToken
        );
    }

    /// <summary>Writes a global setting value inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="setting">The setting to write.</param>
    /// <param name="value">The value; <see langword="null" /> clears the global value.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    public Task SetGlobalAsync<T>(Setting<T> setting, T value, CancellationToken cancellationToken = default)
    {
        return SetAsync(
            setting,
            value,
            SettingValueProviderNames.Global,
            providerKey: null,
            cancellationToken: cancellationToken
        );
    }

    /// <summary>
    /// Removes the value stored for the global level inside the bound unit's transaction, so the level inherits again. It also removes
    /// a value at a level the setting no longer allows.
    /// </summary>
    /// <param name="setting">The setting to clear.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="setting" /> is <see langword="null" />.</exception>
    public Task UnsetGlobalAsync(Setting setting, CancellationToken cancellationToken = default)
    {
        return UnsetAsync(setting, SettingValueProviderNames.Global, providerKey: null, cancellationToken);
    }

    /// <summary>Writes several setting values for the global level inside the bound unit's transaction, as one batch.</summary>
    /// <param name="values">The setting names and their stored text; a <see langword="null" /> value clears the setting.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="values" /> is <see langword="null" />.</exception>
    public Task SetAllGlobalAsync(
        IReadOnlyDictionary<string, string?> values,
        CancellationToken cancellationToken = default
    )
    {
        return SetAsync(values, SettingValueProviderNames.Global, providerKey: null, cancellationToken);
    }

    /// <summary>Writes a setting value for a tenant inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="setting">The setting to write.</param>
    /// <param name="value">The value; <see langword="null" /> clears the tenant's value.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="setting" /> or <paramref name="tenantId" /> is <see langword="null" />.</exception>
    public Task SetForTenantAsync<T>(
        Setting<T> setting,
        T value,
        string tenantId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(tenantId);

        return SetAsync(setting, value, SettingValueProviderNames.Tenant, tenantId, cancellationToken);
    }

    /// <summary>
    /// Removes the value stored for a tenant inside the bound unit's transaction, so it inherits again. It also removes
    /// a value at a level the setting no longer allows.
    /// </summary>
    /// <param name="setting">The setting to clear.</param>
    /// <param name="tenantId">The tenant id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="setting" /> or <paramref name="tenantId" /> is <see langword="null" />.</exception>
    public Task UnsetForTenantAsync(Setting setting, string tenantId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(tenantId);

        return UnsetAsync(setting, SettingValueProviderNames.Tenant, tenantId, cancellationToken);
    }

    /// <summary>Writes several setting values for a tenant inside the bound unit's transaction, as one batch.</summary>
    /// <param name="values">The setting names and their stored text; a <see langword="null" /> value clears the setting.</param>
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

        return SetAsync(values, SettingValueProviderNames.Tenant, tenantId, cancellationToken);
    }

    /// <summary>Writes a setting value for a user inside the bound unit's transaction.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="setting">The setting to write.</param>
    /// <param name="value">The value; <see langword="null" /> clears the user's value.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="setting" /> or <paramref name="userId" /> is <see langword="null" />.</exception>
    public Task SetForUserAsync<T>(
        Setting<T> setting,
        T value,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(userId);

        return SetAsync(setting, value, SettingValueProviderNames.User, userId, cancellationToken);
    }

    /// <summary>
    /// Removes the value stored for a user inside the bound unit's transaction, so it inherits again. It also removes
    /// a value at a level the setting no longer allows.
    /// </summary>
    /// <param name="setting">The setting to clear.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the write ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="setting" /> or <paramref name="userId" /> is <see langword="null" />.</exception>
    public Task UnsetForUserAsync(Setting setting, string userId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(userId);

        return UnsetAsync(setting, SettingValueProviderNames.User, userId, cancellationToken);
    }

    /// <summary>Writes several setting values for a user inside the bound unit's transaction, as one batch.</summary>
    /// <param name="values">The setting names and their stored text; a <see langword="null" /> value clears the setting.</param>
    /// <param name="userId">The user id.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task that completes when the writes ran inside the unit's transaction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="values" /> or <paramref name="userId" /> is <see langword="null" />.</exception>
    public Task SetAllForUserAsync(
        IReadOnlyDictionary<string, string?> values,
        string userId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(userId);

        return SetAsync(values, SettingValueProviderNames.User, userId, cancellationToken);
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
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task DeleteAsync(string providerName, string providerKey, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(providerKey);

        return _settings.DeleteAsync(_unitOfWork, providerName, providerKey, cancellationToken);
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
    /// <exception cref="NotSupportedException">The provider or the configured storage cannot write inside a unit of work.</exception>
    public Task DeleteAsync(
        string providerName,
        IReadOnlyCollection<string> providerKeys,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(providerKeys);

        return _settings.DeleteAsync(_unitOfWork, providerName, providerKeys, cancellationToken);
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
    /// <c>"Edition"</c>, or <c>"User"</c>), or the provider or configured storage cannot run prefix deletion inside a
    /// unit of work.
    /// </exception>
    public Task DeleteByProviderKeyPrefixAsync(
        string providerName,
        string providerKeyPrefix,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(providerKeyPrefix);

        return _settings.DeleteByProviderKeyPrefixAsync(
            _unitOfWork,
            providerName,
            providerKeyPrefix,
            cancellationToken
        );
    }
}
