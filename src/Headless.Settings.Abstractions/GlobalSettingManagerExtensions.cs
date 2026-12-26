// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Settings;

/// <summary>The reads and writes of <see cref="ISettingManager"/> at the global level.</summary>
[PublicAPI]
public static class GlobalSettingManagerExtensions
{
    extension(ISettingManager settingManager)
    {
        /// <summary>Reads the value in effect at the global level, whoever the current user and tenant are.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="setting">The setting to read.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>The stored value, or what the level inherits, or the default the setting was defined with.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setting"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The setting is not defined.</exception>
        /// <exception cref="InvalidOperationException">The stored text is not a <typeparamref name="T"/>.</exception>
        public Task<T> GetGlobalAsync<T>(Setting<T> setting, CancellationToken cancellationToken = default)
        {
            return settingManager.ReadTypedAsync(
                setting,
                SettingValueProviderNames.Global,
                providerKey: null,
                cancellationToken
            );
        }

        /// <summary>Returns the stored text of every setting at the global level.</summary>
        /// <param name="fallback">When <see langword="true"/>, a setting with no value there shows what it inherits.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>One <see cref="SettingValue"/> for each setting that has a value.</returns>
        public Task<IReadOnlyList<SettingValue>> GetAllGlobalAsync(
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            return settingManager.GetAllAsync(
                SettingValueProviderNames.Global,
                providerKey: null,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Returns the stored text of a set of settings at the global level.</summary>
        /// <param name="settings">The settings to resolve. Duplicate names resolve once.</param>
        /// <param name="fallback">When <see langword="true"/>, a setting with no value there shows what it inherits.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>One <see cref="SettingValue"/> for each requested setting that has a value.</returns>
        public Task<IReadOnlyList<SettingValue>> GetAllGlobalAsync(
            IReadOnlyCollection<Setting> settings,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            return settingManager.GetAllAsync(
                settings,
                SettingValueProviderNames.Global,
                providerKey: null,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Stores a value at the global level.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="setting">The setting to write.</param>
        /// <param name="value">The value. A <see langword="null"/> clears the stored value, so the level inherits again.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="setting"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">
        /// The setting is not defined or does not allow a value at this level, or no writable provider serves the level.
        /// </exception>
        public Task SetGlobalAndCommitAsync<T>(
            Setting<T> setting,
            T value,
            CancellationToken cancellationToken = default
        )
        {
            return settingManager.SetAndCommitAsync(
                setting,
                value,
                SettingValueProviderNames.Global,
                providerKey: null,
                cancellationToken
            );
        }

        /// <summary>
        /// Stores several values at the global level as one batch, announced in one <see cref="SettingChangedMessage"/>.
        /// </summary>
        /// <param name="values">
        /// The new values as stored text, keyed by setting name. A <see langword="null"/> value clears that setting. An
        /// empty dictionary writes nothing and announces nothing.
        /// </param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <remarks>
        /// Use it instead of consecutive single writes when the values form one policy: every name is checked before
        /// anything is written, the built-in stores commit the batch in one transaction, and readers never observe a mix of
        /// old and new values.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="values"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">
        /// A setting is not defined or does not allow a value at this level, or no writable provider serves the level.
        /// </exception>
        public Task SetAllGlobalAndCommitAsync(
            IReadOnlyDictionary<string, string?> values,
            CancellationToken cancellationToken = default
        )
        {
            return settingManager.SetAndCommitAsync(
                values,
                SettingValueProviderNames.Global,
                providerKey: null,
                cancellationToken
            );
        }

        /// <summary>
        /// Removes the value stored at the global level, so the level inherits again. It also removes a value the setting no longer
        /// allows there.
        /// </summary>
        /// <param name="setting">The setting to clear.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="setting"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The setting is not defined.</exception>
        public Task UnsetGlobalAndCommitAsync(Setting setting, CancellationToken cancellationToken = default)
        {
            return settingManager.UnsetAndCommitAsync(
                setting,
                SettingValueProviderNames.Global,
                providerKey: null,
                cancellationToken
            );
        }
    }
}
