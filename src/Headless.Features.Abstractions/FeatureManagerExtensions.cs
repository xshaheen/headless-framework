// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Headless.Serializer;

namespace Headless.Features;

/// <summary>General-purpose extension members on <see cref="IFeatureManager"/>.</summary>
[PublicAPI]
public static class FeatureManagerExtensions
{
    extension(IFeatureManager featureManager)
    {
        /// <summary>Returns <see langword="true"/> when the feature with <paramref name="name"/> is enabled.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns><see langword="true"/> if the stored value parses to <see langword="true"/>; <see langword="false"/> when the value is absent or parses to <see langword="false"/>.</returns>
        /// <exception cref="InvalidOperationException">The stored value for the feature is not a valid boolean string.</exception>
        public async Task<bool> IsEnabledAsync(string name, CancellationToken cancellationToken = default)
        {
            var featureValue = await featureManager
                .GetAsync(name, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrEmpty(featureValue?.Value))
            {
                return false;
            }

            try
            {
                return bool.Parse(featureValue.Value);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException(
                    $"The value '{featureValue.Value}' for the feature '{name}' should be a boolean, but was not!",
                    e
                );
            }
        }

        /// <summary>Checks whether the given features satisfy the <paramref name="requiresAll"/> policy.</summary>
        /// <param name="requiresAll">
        /// When <see langword="true"/>, all features in <paramref name="featureNames"/> must be enabled.
        /// When <see langword="false"/>, at least one must be enabled.
        /// </param>
        /// <param name="featureNames">The feature names to evaluate. An empty or <see langword="null"/> array returns <see langword="true"/>.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns><see langword="true"/> when the policy is satisfied; otherwise <see langword="false"/>.</returns>
        /// <exception cref="InvalidOperationException">A stored feature value is not a valid boolean string.</exception>
        public async Task<bool> IsEnabledAsync(
            bool requiresAll,
            string[] featureNames,
            CancellationToken cancellationToken = default
        )
        {
            if (featureNames.IsNullOrEmpty())
            {
                return true;
            }

            // One batched read resolves every name; the previous per-name loop walked the provider chain once
            // per feature. A defined name always appears in the batch (a feature with no value carries a null
            // value), so an absent name is not defined: GetAsync then reproduces the manager's not-defined
            // error for it, as the per-name loop did, rather than silently treating it as disabled.
            var values = await featureManager.GetAllAsync(featureNames, cancellationToken).ConfigureAwait(false);

            return await featureManager
                .IsEnabledAsync(requiresAll, featureNames, values, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Checks the <paramref name="requiresAll"/> policy against values already read with
        /// <see cref="IFeatureManager.GetAllAsync(IReadOnlyCollection{string}, CancellationToken)"/>, so a caller holding
        /// several feature checks can read every name once and evaluate each check from the same values.
        /// </summary>
        /// <param name="requiresAll">Whether every feature must be enabled, or at least one.</param>
        /// <param name="featureNames">The feature names to evaluate, at least one.</param>
        /// <param name="values">The batch read covering <paramref name="featureNames"/>.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="InvalidOperationException">A stored feature value is not a valid boolean string.</exception>
        internal async Task<bool> IsEnabledAsync(
            bool requiresAll,
            string[] featureNames,
            Dictionary<string, FeatureValue> values,
            CancellationToken cancellationToken
        )
        {
            // Names are evaluated and parsed in order with the same short-circuit points as before: a value
            // after the decision is never parsed, so an invalid boolean there still goes unreported.
            foreach (var featureName in featureNames)
            {
                var featureValue = values.TryGetValue(featureName, out var value)
                    ? value
                    : await featureManager
                        .GetAsync(featureName, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);

                var isEnabled = _IsEnabled(featureValue, featureName);

                if (requiresAll)
                {
                    if (!isEnabled)
                    {
                        return false;
                    }
                }
                else if (isEnabled)
                {
                    return true;
                }
            }

            return requiresAll;
        }

        /// <summary>Parses a stored feature value as a boolean, throwing when it is not one.</summary>
        /// <exception cref="InvalidOperationException">The stored value for the feature is not a valid boolean string.</exception>
        private static bool _IsEnabled(FeatureValue? featureValue, string featureName)
        {
            if (string.IsNullOrEmpty(featureValue?.Value))
            {
                return false;
            }

            try
            {
                return bool.Parse(featureValue.Value);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException(
                    $"The value '{featureValue.Value}' for the feature '{featureName}' should be a boolean, but was not!",
                    e
                );
            }
        }

        /// <summary>Gets a feature value and deserializes it to <typeparamref name="T"/>.</summary>
        /// <typeparam name="T">The target type to deserialize the stored JSON value into.</typeparam>
        /// <param name="name">The feature name.</param>
        /// <param name="providerName">The provider to query. When <see langword="null"/>, uses the first provider with a value.</param>
        /// <param name="providerKey">Provider-specific key (e.g., tenant ID). When <see langword="null"/>, uses the provider's default logic.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers when the specified provider has no value.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>The deserialized value, or <see langword="default"/> when the feature has no value.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
        public async Task<T?> GetAsync<T>(
            string name,
            string? providerName = null,
            string? providerKey = null,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(featureManager);
            Argument.IsNotNull(name);

            var value = await featureManager
                .GetAsync(name, providerName, providerKey, fallback, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return string.IsNullOrEmpty(value.Value)
                ? default
                : JsonSerializer.Deserialize<T>(value.Value, StorageJson.For(featureManager));
        }

        /// <summary>Throws <see cref="Headless.Primitives.ConflictException"/> when the feature with <paramref name="featureName"/> is not enabled.</summary>
        /// <param name="featureName">The feature that must be enabled.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is currently unavailable or disabled.</exception>
        /// <exception cref="InvalidOperationException">The stored feature value is not a valid boolean string.</exception>
        public async Task EnsureEnabledAsync(string featureName, CancellationToken cancellationToken = default)
        {
            if (await featureManager.IsEnabledAsync(featureName, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var error = FeatureErrors
                .FeatureCurrentlyNotAvailable()
                .WithParam("Type", "Single")
                .WithParam("FeatureNames", new[] { featureName });

            throw Error.Conflict(error);
        }

        /// <summary>
        /// Throws <see cref="Headless.Primitives.ConflictException"/> when the given features do not satisfy
        /// the <paramref name="requiresAll"/> policy.
        /// </summary>
        /// <param name="requiresAll">
        /// When <see langword="true"/>, all features must be enabled.
        /// When <see langword="false"/>, at least one must be enabled.
        /// </param>
        /// <param name="featureNames">The feature names to evaluate. An empty or <see langword="null"/> array is treated as satisfied (no exception).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="Headless.Primitives.ConflictException">The required feature(s) are currently unavailable or disabled.</exception>
        /// <exception cref="InvalidOperationException">A stored feature value is not a valid boolean string.</exception>
        public async Task EnsureEnabledAsync(
            bool requiresAll,
            string[] featureNames,
            CancellationToken cancellationToken = default
        )
        {
            if (featureNames.IsNullOrEmpty())
            {
                return;
            }

            // One batched read resolves every name; the previous per-name loop walked the provider chain once
            // per feature. A defined name always appears in the batch (a feature with no value carries a null
            // value), so an absent name is not defined: GetAsync then reproduces the manager's not-defined
            // error for it, as the per-name loop did, rather than silently treating it as disabled.
            var values = await featureManager.GetAllAsync(featureNames, cancellationToken).ConfigureAwait(false);

            // Names are evaluated and parsed in order with the same short-circuit points as before: a value
            // after the decision is never parsed, so an invalid boolean there still goes unreported.
            foreach (var featureName in featureNames)
            {
                var featureValue = values.TryGetValue(featureName, out var value)
                    ? value
                    : await featureManager
                        .GetAsync(featureName, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);

                var isEnabled = _IsEnabled(featureValue, featureName);

                if (requiresAll)
                {
                    if (!isEnabled)
                    {
                        var error = FeatureErrors
                            .FeatureCurrentlyNotAvailable()
                            .WithParam("Type", "And")
                            .WithParam("FeatureNames", featureNames);

                        throw Error.Conflict(error);
                    }
                }
                else if (isEnabled)
                {
                    return;
                }
            }

            if (requiresAll)
            {
                return;
            }

            var orError = FeatureErrors
                .FeatureCurrentlyNotAvailable()
                .WithParam("Type", "Or")
                .WithParam("FeatureNames", featureNames);

            throw Error.Conflict(orError);
        }

        /// <summary>Grants a feature by setting its value to <c>"true"</c> for the given provider and key, forcing the write even when the value matches the fallback.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="providerName">The provider to write the value to.</param>
        /// <param name="providerKey">The provider-specific key (e.g., tenant ID or edition ID).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined, the provider is not registered, or the provider is read-only.</exception>
        public Task GrantAsync(
            string name,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            return featureManager.SetAsync(
                name,
                "true",
                providerName,
                providerKey,
                forceToSet: true,
                cancellationToken
            );
        }

        /// <summary>Grants several features as one batch by setting each value to <c>"true"</c> for the given provider and key, forcing every write even when it matches the fallback.</summary>
        /// <param name="names">The feature names to grant. Duplicate names fold into one entry.</param>
        /// <param name="providerName">The provider to write the values to.</param>
        /// <param name="providerKey">The provider-specific key (e.g., tenant ID or edition ID).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="names"/>, any element of <paramref name="names"/>, or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined, the provider is not registered, or the provider is read-only.</exception>
        public Task GrantAsync(
            IReadOnlyCollection<string> names,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(names);

            var values = new Dictionary<string, string?>(names.Count, StringComparer.Ordinal);

            foreach (var name in names)
            {
                Argument.IsNotNull(name);
                values[name] = "true";
            }

            return featureManager.SetAsync(values, providerName, providerKey, forceToSet: true, cancellationToken);
        }

        /// <summary>Revokes a feature by setting its value to <c>"false"</c> for the given provider and key, forcing the write even when the value matches the fallback.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="providerName">The provider to write the value to.</param>
        /// <param name="providerKey">The provider-specific key (e.g., tenant ID or edition ID).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined, the provider is not registered, or the provider is read-only.</exception>
        public Task RevokeAsync(
            string name,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            return featureManager.SetAsync(
                name,
                "false",
                providerName,
                providerKey,
                forceToSet: true,
                cancellationToken
            );
        }

        /// <summary>Revokes several features as one batch by setting each value to <c>"false"</c> for the given provider and key, forcing every write even when it matches the fallback.</summary>
        /// <param name="names">The feature names to revoke. Duplicate names fold into one entry.</param>
        /// <param name="providerName">The provider to write the values to.</param>
        /// <param name="providerKey">The provider-specific key (e.g., tenant ID or edition ID).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="names"/>, any element of <paramref name="names"/>, or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined, the provider is not registered, or the provider is read-only.</exception>
        public Task RevokeAsync(
            IReadOnlyCollection<string> names,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(names);

            var values = new Dictionary<string, string?>(names.Count, StringComparer.Ordinal);

            foreach (var name in names)
            {
                Argument.IsNotNull(name);
                values[name] = "false";
            }

            return featureManager.SetAsync(values, providerName, providerKey, forceToSet: true, cancellationToken);
        }
    }
}
