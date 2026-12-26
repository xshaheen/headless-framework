// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Serializer;

namespace Headless.Settings;

/// <summary>The typed reads and writes of <see cref="ISettingManager"/>.</summary>
[PublicAPI]
public static class SettingManagerExtensions
{
    extension(ISettingManager settingManager)
    {
        /// <summary>Reads the value in effect for the current user, tenant, and host.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="setting">The setting to read.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>
        /// The stored value of the narrowest level that has one, or else the default the setting was defined with. A
        /// boolean accepts any letter case, and a blank one is <see langword="false"/>.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="setting"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The setting is not defined.</exception>
        /// <exception cref="InvalidOperationException">The stored text is not a <typeparamref name="T"/>.</exception>
        public Task<T> GetAsync<T>(Setting<T> setting, CancellationToken cancellationToken = default)
        {
            return settingManager.ReadTypedAsync(setting, providerName: null, providerKey: null, cancellationToken);
        }

        /// <summary>Stores a value through one provider, also when it equals the inherited value.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="setting">The setting to write.</param>
        /// <param name="value">The value. A <see langword="null"/> clears the stored value, so the level inherits again.</param>
        /// <param name="providerName">The provider that stores the value, such as <see cref="SettingValueProviderNames.Tenant"/>.</param>
        /// <param name="providerKey">The tenant or user id, or <see langword="null"/> for the provider's current one.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="setting"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">
        /// The setting is not defined, the provider's level is narrower than the setting's <see cref="Setting.Scope"/>, or
        /// the provider is not registered or is read-only.
        /// </exception>
        public Task SetAndCommitAsync<T>(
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
                [setting.Name] = StoredValueText.Write(value, StorageJson.For(settingManager)),
            };

            return settingManager.SetAndCommitAsync(values, providerName, providerKey, cancellationToken);
        }

        /// <summary>
        /// Removes the value one provider stores, so the level inherits again. It also removes a value at a level the
        /// setting no longer allows.
        /// </summary>
        /// <param name="setting">The setting to clear.</param>
        /// <param name="providerName">The provider that stores the value, such as <see cref="SettingValueProviderNames.Tenant"/>.</param>
        /// <param name="providerKey">The tenant or user id, or <see langword="null"/> for the provider's current one.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="setting"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">
        /// The setting is not defined, or the provider is not registered or is read-only.
        /// </exception>
        public Task UnsetAndCommitAsync(
            Setting setting,
            string providerName,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(setting);

            var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [setting.Name] = null };

            return settingManager.SetAndCommitAsync(values, providerName, providerKey, cancellationToken);
        }

        internal async Task<T> ReadTypedAsync<T>(
            Setting<T> setting,
            string? providerName,
            string? providerKey,
            CancellationToken cancellationToken
        )
        {
            Argument.IsNotNull(setting);

            var options = StorageJson.For(settingManager);
            var stored = await settingManager
                .GetValueAsync(setting, providerName, providerKey, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (StoredValueText.TryRead(stored.Value, options, "setting", setting.Name, out T? value))
            {
                return value!;
            }

            // A setting that does not inherit, or whose stored text is blank, stops the walk above its default.
            var declared = await settingManager
                .GetValueAsync(
                    setting,
                    SettingValueProviderNames.DefaultValue,
                    providerKey: null,
                    fallback: false,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (StoredValueText.TryRead(declared.Value, options, "setting", setting.Name, out value))
            {
                return value!;
            }

            // Only a nullable T can be defined with no default, and its null is the value.
            return default(T) is null
                ? value!
                : throw new InvalidOperationException(
                    $"The setting '{setting.Name}' has no stored value and no default it may use. "
                        + $"Define it with a default value, and list '{SettingValueProviderNames.DefaultValue}' when the definition limits its providers."
                );
        }
    }
}
