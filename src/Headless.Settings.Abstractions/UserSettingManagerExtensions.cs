// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Settings;

/// <summary>The reads and writes of <see cref="ISettingManager"/> at the level of one user.</summary>
[PublicAPI]
public static class UserSettingManagerExtensions
{
    extension(ISettingManager settingManager)
    {
        /// <summary>Reads the value in effect at the level of one user, whoever the current user and tenant are.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="setting">The setting to read.</param>
        /// <param name="userId">The user id.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>The stored value, or what the level inherits, or the default the setting was defined with.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="setting"/> or <paramref name="userId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The setting is not defined.</exception>
        /// <exception cref="InvalidOperationException">The stored text is not a <typeparamref name="T"/>.</exception>
        public Task<T> GetForUserAsync<T>(
            Setting<T> setting,
            string userId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(userId);

            return settingManager.ReadTypedAsync(setting, SettingValueProviderNames.User, userId, cancellationToken);
        }

        /// <summary>Returns the stored text of every setting at the level of one user.</summary>
        /// <param name="userId">The user id.</param>
        /// <param name="fallback">When <see langword="true"/>, a setting with no value there shows what it inherits.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>One <see cref="SettingValue"/> for each setting that has a value.</returns>
        public Task<IReadOnlyList<SettingValue>> GetAllForUserAsync(
            string userId,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(userId);

            return settingManager.GetAllAsync(SettingValueProviderNames.User, userId, fallback, cancellationToken);
        }

        /// <summary>Returns the stored text of a set of settings at the level of one user.</summary>
        /// <param name="settings">The settings to resolve. Duplicate names resolve once.</param>
        /// <param name="userId">The user id.</param>
        /// <param name="fallback">When <see langword="true"/>, a setting with no value there shows what it inherits.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>One <see cref="SettingValue"/> for each requested setting that has a value.</returns>
        public Task<IReadOnlyList<SettingValue>> GetAllForUserAsync(
            IReadOnlyCollection<Setting> settings,
            string userId,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(userId);

            return settingManager.GetAllAsync(
                settings,
                SettingValueProviderNames.User,
                userId,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Stores a value at the level of one user.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="setting">The setting to write.</param>
        /// <param name="value">The value. A <see langword="null"/> clears the stored value, so the level inherits again.</param>
        /// <param name="userId">The user id.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="setting"/> or <paramref name="userId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">
        /// The setting is not defined or does not allow a value at this level, or no writable provider serves the level.
        /// </exception>
        public Task SetForUserAndCommitAsync<T>(
            Setting<T> setting,
            T value,
            string userId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(userId);

            return settingManager.SetAndCommitAsync(
                setting,
                value,
                SettingValueProviderNames.User,
                userId,
                cancellationToken
            );
        }

        /// <summary>
        /// Stores several values at the level of one user as one batch, announced in one <see cref="SettingChangedMessage"/>.
        /// </summary>
        /// <param name="values">
        /// The new values as stored text, keyed by setting name. A <see langword="null"/> value clears that setting. An
        /// empty dictionary writes nothing and announces nothing.
        /// </param>
        /// <param name="userId">The user id.</param>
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
        public Task SetAllForUserAndCommitAsync(
            IReadOnlyDictionary<string, string?> values,
            string userId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(userId);

            return settingManager.SetAndCommitAsync(values, SettingValueProviderNames.User, userId, cancellationToken);
        }

        /// <summary>
        /// Removes the value stored at the level of one user, so the level inherits again. It also removes a value the setting no longer
        /// allows there.
        /// </summary>
        /// <param name="setting">The setting to clear.</param>
        /// <param name="userId">The user id.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="setting"/> or <paramref name="userId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The setting is not defined.</exception>
        public Task UnsetForUserAndCommitAsync(
            Setting setting,
            string userId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(userId);

            return settingManager.UnsetAndCommitAsync(
                setting,
                SettingValueProviderNames.User,
                userId,
                cancellationToken
            );
        }
    }
}
