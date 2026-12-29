// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Settings;

/// <summary>Reads and writes setting values across one or more value providers.</summary>
public interface ISettingManager
{
    /// <summary>
    /// Returns the stored text of a setting and the provider that supplied it, for an administration screen. Application
    /// code reads the value with <c>GetAsync(setting)</c>.
    /// </summary>
    /// <param name="setting">The setting to read.</param>
    /// <param name="providerName">
    /// The name of the provider to query. When <see langword="null"/>, the value is retrieved from
    /// the first provider (in registration order) that has a value for the setting.
    /// </param>
    /// <param name="providerKey">
    /// A provider-specific discriminator (e.g. a tenant ID or user ID). When <see langword="null"/>,
    /// each provider applies its own default key resolution logic.
    /// </param>
    /// <param name="fallback">
    /// When <see langword="true"/>, the lookup falls back to subsequent providers if the selected
    /// provider has no value for the setting.
    /// </param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>
    /// A never-<see langword="null"/> <see cref="SettingValue"/>. On a miss its
    /// <see cref="SettingValue.Value"/> and <see cref="SettingValue.Provider"/> are both
    /// <see langword="null"/>; otherwise <see cref="SettingValue.Provider"/> identifies the
    /// resolving provider.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="setting"/> is <see langword="null"/>.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">The setting is not defined.</exception>
    Task<SettingValue> GetValueAsync(
        Setting setting,
        string? providerName = null,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns the current values of a set of settings.</summary>
    /// <param name="settings">The settings to resolve. Duplicate names resolve once.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>
    /// A dictionary keyed by setting name. Settings that have no value still appear in the
    /// dictionary with a <see cref="SettingValue"/> whose <see cref="SettingValue.Value"/> is
    /// <see langword="null"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    Task<Dictionary<string, SettingValue>> GetAllAsync(
        IReadOnlyCollection<Setting> settings,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns all setting values from a specific provider.</summary>
    /// <param name="providerName">The name of the provider to query.</param>
    /// <param name="providerKey">
    /// A provider-specific discriminator (e.g. a tenant ID or user ID). When <see langword="null"/>,
    /// each provider applies its own default key resolution logic.
    /// </param>
    /// <param name="fallback">
    /// When <see langword="true"/>, values not found in <paramref name="providerName"/> fall back
    /// to subsequent providers.
    /// </param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>A read-only list of <see cref="SettingValue"/> instances for all settings served by the provider.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> is <see langword="null"/>.</exception>
    Task<IReadOnlyList<SettingValue>> GetAllAsync(
        string providerName,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns the values of a set of settings from a specific provider.</summary>
    /// <param name="settings">The settings to resolve. Duplicate names resolve once.</param>
    /// <param name="providerName">The name of the provider to query.</param>
    /// <param name="providerKey">
    /// A provider-specific discriminator (e.g. a tenant ID or user ID). When <see langword="null"/>,
    /// each provider applies its own default key resolution logic.
    /// </param>
    /// <param name="fallback">
    /// When <see langword="true"/>, values not found in <paramref name="providerName"/> fall back
    /// to subsequent providers.
    /// </param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>A read-only list of <see cref="SettingValue"/> instances for the requested settings that resolved.</returns>
    /// <remarks>
    /// Prefer this over <see cref="GetAllAsync(IReadOnlyCollection{Setting}, CancellationToken)"/> when the values
    /// belong to one scope rather than to the caller. That overload walks the whole provider
    /// chain, so a per-user or per-tenant value can shadow an application-wide one, which is wrong for
    /// a value that is meant to be the same for everybody.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> is <see langword="null"/>.</exception>
    Task<IReadOnlyList<SettingValue>> GetAllAsync(
        IReadOnlyCollection<Setting> settings,
        string providerName,
        string? providerKey = null,
        bool fallback = true,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Persists several setting values through a specific provider and announces them in one
    /// <see cref="SettingChangedMessage"/>.
    /// </summary>
    /// <param name="values">
    /// The new values as stored text, keyed by setting name. Each value is stored as given, also when it equals the inherited value. A
    /// <see langword="null"/> value clears that setting, so the scope inherits again. An empty dictionary writes nothing
    /// and announces nothing.
    /// </param>
    /// <param name="providerName">The name of the provider that will store the values.</param>
    /// <param name="providerKey">
    /// A provider-specific discriminator (e.g. a tenant ID or user ID).
    /// Pass <see langword="null"/> to use the provider's default key.
    /// </param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <remarks>
    /// Every name, the provider, and its writability are checked before anything is written, so a rejected batch
    /// changes nothing. The built-in store providers then write the whole batch in one transaction: a failed write
    /// leaves every value as it was, and no announcement goes out. A custom provider that does not override
    /// <c>ISettingValueProvider.SetAllAsync</c> writes one value at a time and gives no such guarantee.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// A setting in <paramref name="values"/> is not defined, a new value is for a level narrower than the setting's
    /// <see cref="Setting.Scope"/>, or the provider named <paramref name="providerName"/> is not registered or is read-only.
    /// A <see langword="null"/> is accepted at every level, so a value stored before the scope was narrowed can be removed.
    /// </exception>
    Task SetAndCommitAsync(
        IReadOnlyDictionary<string, string?> values,
        string providerName,
        string? providerKey,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Reads a group of settings in one provider scope together with the group's version, for an edit form that saves
    /// them back with <see cref="SetVersionedAndCommitAsync"/>.
    /// </summary>
    /// <param name="settings">The settings of the group. Save back exactly this set.</param>
    /// <param name="providerName">The provider whose scope the form edits, for example <c>"Tenant"</c>.</param>
    /// <param name="providerKey">
    /// The provider-specific key (e.g. a tenant ID). When <see langword="null"/>, the provider resolves its default key,
    /// such as the current tenant.
    /// </param>
    /// <param name="fallback">
    /// When <see langword="true"/>, an inherited setting that this scope does not store shows the value the next
    /// provider supplies. The version never covers those inherited values, so a form that saves an inherited value
    /// back unchanged stores it as an override, even after the inherited value changed, without a version mismatch.
    /// Leave it <see langword="false"/> for an edit form, or send back only the values the user changed.
    /// </param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>
    /// One <see cref="SettingValue"/> per requested name, in no particular order, read from storage rather than the
    /// cache, and the group's version.
    /// </returns>
    /// <remarks>
    /// The version represents the current stored rows, not write history. An unchanged save preserves it. A return to
    /// the absent representation can reuse it. With fallback disabled, the default, it serves as a scope-local HTTP <c>ETag</c>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="settings"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="settings"/> is empty.</exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// A setting is not defined or does not allow the provider or its level, or the provider is not registered or is read-only.
    /// </exception>
    /// <exception cref="NotSupportedException">
    /// The provider's storage cannot version its values, or more than one provider is registered under the name.
    /// </exception>
    Task<VersionedSettingValues> GetVersionedAsync(
        IReadOnlyCollection<Setting> settings,
        string providerName,
        string? providerKey = null,
        bool fallback = false,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Saves a group of settings read with <see cref="GetVersionedAsync"/> only while its stored representation
    /// still matches that version in the same scope.
    /// </summary>
    /// <param name="values">
    /// The new values keyed by setting name, for exactly the names the version was read for. Each value is stored as
    /// given, also when it equals the inherited value. A <see langword="null"/> value clears that setting.
    /// </param>
    /// <param name="providerName">The provider that will store the values.</param>
    /// <param name="providerKey">The provider-specific key, as passed to <see cref="GetVersionedAsync"/>.</param>
    /// <param name="expectedVersion">The <see cref="VersionedSettingValues.Version"/> the caller read.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <remarks>
    /// The check and the write run in one transaction that locks the provider and key against every other write. Of two
    /// saves that change the same group from one version, at most one succeeds. An unchanged save writes nothing and
    /// preserves the token. A successful save announces one <see cref="SettingChangedMessage"/>. The returned token is computed inside the transaction.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="values"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="values"/> is empty, or <paramref name="expectedVersion"/> is empty or white space.</exception>
    /// <exception cref="Headless.Primitives.VersionMismatchException">
    /// The group changed after <paramref name="expectedVersion"/> was read (subclass of <see cref="Headless.Primitives.ConflictException"/>
    /// with error code <c>g:setting_version_mismatch</c>, also raised when the names differ from the ones read). The
    /// Headless API exception handler maps this to 412 (<c>g:precondition_failed</c>) when the endpoint accepted an
    /// <c>If-Match</c> tag, and to 409 otherwise.
    /// </exception>
    /// <exception cref="Headless.Primitives.ConflictException">
    /// A setting is not defined or does not allow the provider or its level, or the provider is not registered or is read-only.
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

    /// <summary>Deletes all setting values stored under a specific provider and key.</summary>
    /// <remarks>
    /// Every writable provider registered under <paramref name="providerName"/> deletes its own values. A read-only
    /// provider deletes nothing. For a name no provider is registered under, the values left in the setting store are
    /// deleted, so an application can clean up after a provider it retired. The Global provider keeps one scope, so it
    /// deletes every global value whatever <paramref name="providerKey"/> is.
    /// </remarks>
    /// <param name="providerName">The name of the provider whose values will be deleted.</param>
    /// <param name="providerKey">The provider-specific discriminator identifying the scope to clear.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <exception cref="ArgumentNullException"><paramref name="providerName"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="providerKey"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="providerName"/> or <paramref name="providerKey"/> starts or ends with white space, or contains a
    /// NUL character or an unpaired UTF-16 surrogate.
    /// </exception>
    Task DeleteAndCommitAsync(string providerName, string providerKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes all setting values stored under each of <paramref name="providerKeys"/> for
    /// <paramref name="providerName"/> in one operation, refreshing their cache entries and announcing each affected
    /// key.
    /// </summary>
    /// <remarks>
    /// Every writable provider registered under <paramref name="providerName"/> deletes its own values. A read-only
    /// provider deletes nothing. For a name no provider is registered under, the values left in the setting store are
    /// deleted, so an application can clean up after a provider it retired. The Global provider keeps one scope, so a
    /// non-empty collection deletes every global value once.
    /// </remarks>
    /// <param name="providerName">The name of the provider whose values will be deleted.</param>
    /// <param name="providerKeys">The provider-specific discriminators to delete. An empty collection does nothing.</param>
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
    /// Deletes all setting values whose provider key starts with <paramref name="providerKeyPrefix"/> for
    /// <paramref name="providerName"/>, refreshing their cache entries and announcing each affected key. Intended for
    /// custom composite-key providers such as <c>"{tenantId}:{workspaceId}:{userId}"</c>.
    /// </summary>
    /// <remarks>
    /// Setting value tables carry no separate tenant column, so prefix deletion is refused unconditionally for the
    /// built-in single-identity providers (<c>"Global"</c>, <c>"Tenant"</c>, <c>"Edition"</c>, and <c>"User"</c>) to
    /// prevent cross-scope prefix collisions. Custom composite-key providers deriving from
    /// <c>StoreSettingValueProvider</c> can enforce tenant-prefix boundaries through its prefix-validation hook.
    /// </remarks>
    /// <param name="providerName">The name of the custom composite-key provider whose values will be deleted.</param>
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
