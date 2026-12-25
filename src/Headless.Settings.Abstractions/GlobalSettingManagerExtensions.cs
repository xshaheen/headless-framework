// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Settings;

/// <summary>Extensions on <see cref="ISettingManager"/> that scope queries to the <see cref="SettingValueProviderNames.Global"/> provider.</summary>
[PublicAPI]
public static class GlobalSettingManagerExtensions
{
    extension(ISettingManager settingManager)
    {
        /// <summary>Returns <see langword="true"/> when the global setting value equals <c>"true"</c> (case-insensitive).</summary>
        /// <param name="name">The unique name of the setting.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to subsequent providers if no global value is found.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns><see langword="true"/> if the global value is the string <c>"true"</c>; otherwise <see langword="false"/>.</returns>
        public async Task<bool> IsTrueGlobalAsync(
            string name,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            return await settingManager
                .IsTrueAsync(name, SettingValueProviderNames.Global, providerKey: null, fallback, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>Returns <see langword="true"/> when the global setting value equals <c>"false"</c> (case-insensitive).</summary>
        /// <param name="name">The unique name of the setting.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to subsequent providers if no global value is found.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns><see langword="true"/> if the global value is the string <c>"false"</c>; otherwise <see langword="false"/>.</returns>
        public async Task<bool> IsFalseGlobalAsync(
            string name,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            return await settingManager
                .IsFalseAsync(name, SettingValueProviderNames.Global, providerKey: null, fallback, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>Gets the global setting value and deserializes it to <typeparamref name="T"/>.</summary>
        /// <typeparam name="T">The target type to deserialize the stored JSON value into.</typeparam>
        /// <param name="name">The unique name of the setting.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to subsequent providers if no global value is found.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>The deserialized value, or <see langword="default"/> when no global value is present.</returns>
        public Task<T?> GetGlobalAsync<T>(
            string name,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            return settingManager.GetAsync<T>(
                name,
                SettingValueProviderNames.Global,
                providerKey: null,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Returns the raw string global value for the named setting.</summary>
        /// <param name="name">The unique name of the setting.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to subsequent providers if no global value is found.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>The global value string, or <see langword="null"/> if no global value is set.</returns>
        public async Task<string?> GetGlobalAsync(
            string name,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            var settingValue = await settingManager
                .GetAsync(name, SettingValueProviderNames.Global, providerKey: null, fallback, cancellationToken)
                .ConfigureAwait(false);

            return settingValue.Value;
        }

        /// <summary>Returns all setting values from the <see cref="SettingValueProviderNames.Global"/> provider.</summary>
        /// <param name="fallback">When <see langword="true"/>, falls back to subsequent providers for settings without a global value.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>A read-only list of <see cref="SettingValue"/> instances for all settings served by the global provider.</returns>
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

        /// <summary>Returns a named set of setting values from the <see cref="SettingValueProviderNames.Global"/> provider.</summary>
        /// <param name="settingNames">The setting names to resolve. Duplicate names resolve once.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to subsequent providers for settings without a global value.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>A read-only list of <see cref="SettingValue"/> instances for the requested settings that resolved.</returns>
        /// <remarks>
        /// The scope is what makes this different from the name-only batch read, not just the cost. A
        /// value that is application-wide policy must resolve at the global scope, or the signed-in
        /// user's own value shadows it on the read path.
        /// </remarks>
        public Task<IReadOnlyList<SettingValue>> GetAllGlobalAsync(
            IReadOnlyCollection<string> settingNames,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            return settingManager.GetAllAsync(
                settingNames,
                SettingValueProviderNames.Global,
                providerKey: null,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Persists a string setting value at the global scope.</summary>
        /// <param name="name">The unique name of the setting to update.</param>
        /// <param name="value">The value to store, or <see langword="null"/> to clear it.</param>
        /// <param name="cancellationToken">The abort token.</param>
        public Task SetGlobalAsync(string name, string? value, CancellationToken cancellationToken = default)
        {
            return settingManager.SetAsync(
                name,
                value,
                SettingValueProviderNames.Global,
                providerKey: null,
                cancellationToken: cancellationToken
            );
        }

        /// <summary>Serializes <paramref name="value"/> to JSON and persists it at the global scope.</summary>
        /// <typeparam name="T">The type of the value to serialize.</typeparam>
        /// <param name="name">The unique name of the setting to update.</param>
        /// <param name="value">The value to serialize and store, or <see langword="null"/> to store a JSON null.</param>
        /// <param name="cancellationToken">The abort token.</param>
        public Task SetGlobalAsync<T>(string name, T? value, CancellationToken cancellationToken = default)
        {
            return settingManager.SetAsync(
                name,
                value,
                SettingValueProviderNames.Global,
                providerKey: null,
                cancellationToken: cancellationToken
            );
        }

        /// <summary>
        /// Persists several string setting values at the global scope as one batch, announced in one
        /// <see cref="SettingChangedMessage"/>.
        /// </summary>
        /// <param name="values">
        /// The new values keyed by setting name. A <see langword="null"/> value clears that setting. An empty dictionary
        /// writes nothing and announces nothing.
        /// </param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <remarks>
        /// Use it instead of consecutive <c>SetGlobalAsync</c> calls when the values form one policy: every name is
        /// checked before anything is written, the built-in stores commit the batch in one transaction, and readers
        /// never observe a mix of old and new values. To store a typed value the way <c>SetGlobalAsync&lt;T&gt;</c>
        /// does, serialize it with <c>JsonSerializer.Serialize(value, StorageJson.For(settingManager))</c>.
        /// </remarks>
        /// <exception cref="ArgumentNullException"><paramref name="values"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">
        /// A setting in <paramref name="values"/> is not defined, or no writable global provider is registered.
        /// </exception>
        public Task SetAllGlobalAsync(
            IReadOnlyDictionary<string, string?> values,
            CancellationToken cancellationToken = default
        )
        {
            return settingManager.SetAsync(
                values,
                SettingValueProviderNames.Global,
                providerKey: null,
                cancellationToken: cancellationToken
            );
        }
    }
}
