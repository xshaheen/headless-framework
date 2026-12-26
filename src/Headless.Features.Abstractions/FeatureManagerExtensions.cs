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
        /// <summary>Reads the value in effect for the current tenant.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="feature">The feature to read.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>
        /// The value of the first provider that has one, or else the default the feature was defined with. A boolean
        /// accepts any letter case, and a blank one is <see langword="false"/>.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined.</exception>
        /// <exception cref="InvalidOperationException">The stored text is not a <typeparamref name="T"/>.</exception>
        public Task<T> GetAsync<T>(Feature<T> feature, CancellationToken cancellationToken = default)
        {
            return featureManager.ReadTypedAsync(feature, providerName: null, providerKey: null, cancellationToken);
        }

        /// <summary>Returns <see langword="true"/> when <paramref name="feature"/> is enabled.</summary>
        /// <param name="feature">The feature to check.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>The value of the feature; <see langword="false"/> when it has none.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined.</exception>
        /// <exception cref="InvalidOperationException">The stored text is not a boolean.</exception>
        public async Task<bool> IsEnabledAsync(Feature<bool> feature, CancellationToken cancellationToken = default)
        {
            Argument.IsNotNull(feature);

            var featureValue = await featureManager
                .GetValueAsync(feature, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            return _IsEnabled(featureValue, feature);
        }

        /// <summary>Checks whether the given features satisfy the <paramref name="requiresAll"/> policy.</summary>
        /// <param name="requiresAll">
        /// When <see langword="true"/>, all features in <paramref name="features"/> must be enabled.
        /// When <see langword="false"/>, at least one must be enabled.
        /// </param>
        /// <param name="features">The features to evaluate. An empty or <see langword="null"/> collection returns <see langword="true"/>.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns><see langword="true"/> when the policy is satisfied; otherwise <see langword="false"/>.</returns>
        /// <exception cref="InvalidOperationException">A stored feature value is not a valid boolean.</exception>
        public async Task<bool> IsEnabledAsync(
            bool requiresAll,
            IReadOnlyCollection<Feature<bool>> features,
            CancellationToken cancellationToken = default
        )
        {
            if (features is null or { Count: 0 })
            {
                return true;
            }

            // One batched read resolves every name; the previous per-name loop walked the provider chain once
            // per feature. A defined name always appears in the batch (a feature with no value carries a null
            // value), so an absent name is not defined: GetValueAsync then reproduces the manager's not-defined
            // error for it, as the per-name loop did, rather than silently treating it as disabled.
            var values = await featureManager.GetAllAsync(features, cancellationToken).ConfigureAwait(false);

            return await featureManager
                .IsEnabledAsync(requiresAll, features, values, cancellationToken)
                .ConfigureAwait(false);
        }

        /// <summary>
        /// Checks the <paramref name="requiresAll"/> policy against values already read with
        /// <see cref="IFeatureManager.GetAllAsync(IReadOnlyCollection{Feature}, CancellationToken)"/>, so a caller holding
        /// several feature checks can read every name once and evaluate each check from the same values.
        /// </summary>
        /// <param name="requiresAll">Whether every feature must be enabled, or at least one.</param>
        /// <param name="features">The features to evaluate, at least one.</param>
        /// <param name="values">The batch read covering <paramref name="features"/>.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="InvalidOperationException">A stored feature value is not a valid boolean.</exception>
        internal async Task<bool> IsEnabledAsync(
            bool requiresAll,
            IReadOnlyCollection<Feature<bool>> features,
            Dictionary<string, FeatureValue> values,
            CancellationToken cancellationToken
        )
        {
            // Names are evaluated and parsed in order with the same short-circuit points as before: a value
            // after the decision is never parsed, so an invalid boolean there still goes unreported.
            foreach (var feature in features)
            {
                var featureValue = values.TryGetValue(feature.Name, out var value)
                    ? value
                    : await featureManager
                        .GetValueAsync(feature, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);

                var isEnabled = _IsEnabled(featureValue, feature);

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
        /// <exception cref="InvalidOperationException">The stored text is not a boolean.</exception>
        private static bool _IsEnabled(FeatureValue? featureValue, Feature<bool> feature)
        {
            return StoredValueText.TryRead(
                    featureValue?.Value,
                    JsonConstants.DefaultStorageJsonOptions,
                    "feature",
                    feature.Name,
                    out bool isEnabled
                ) && isEnabled;
        }

        /// <summary>Throws <see cref="Headless.Primitives.ConflictException"/> when <paramref name="feature"/> is not enabled.</summary>
        /// <param name="feature">The feature that must be enabled.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is currently unavailable or disabled.</exception>
        /// <exception cref="InvalidOperationException">The stored feature value is not a valid boolean.</exception>
        public async Task EnsureEnabledAsync(Feature<bool> feature, CancellationToken cancellationToken = default)
        {
            if (await featureManager.IsEnabledAsync(feature, cancellationToken).ConfigureAwait(false))
            {
                return;
            }

            var error = FeatureErrors
                .FeatureCurrentlyNotAvailable()
                .WithParam("Type", "Single")
                .WithParam("FeatureNames", new[] { feature.Name });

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
        /// <param name="features">The features to evaluate. An empty or <see langword="null"/> collection is treated as satisfied (no exception).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="Headless.Primitives.ConflictException">The required feature(s) are currently unavailable or disabled.</exception>
        /// <exception cref="InvalidOperationException">A stored feature value is not a valid boolean.</exception>
        public async Task EnsureEnabledAsync(
            bool requiresAll,
            IReadOnlyCollection<Feature<bool>> features,
            CancellationToken cancellationToken = default
        )
        {
            if (features is null or { Count: 0 })
            {
                return;
            }

            // One batched read resolves every name; the previous per-name loop walked the provider chain once
            // per feature. A defined name always appears in the batch (a feature with no value carries a null
            // value), so an absent name is not defined: GetValueAsync then reproduces the manager's not-defined
            // error for it, as the per-name loop did, rather than silently treating it as disabled.
            var values = await featureManager.GetAllAsync(features, cancellationToken).ConfigureAwait(false);

            // Names are evaluated and parsed in order with the same short-circuit points as before: a value
            // after the decision is never parsed, so an invalid boolean there still goes unreported.
            foreach (var feature in features)
            {
                var featureValue = values.TryGetValue(feature.Name, out var value)
                    ? value
                    : await featureManager
                        .GetValueAsync(feature, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);

                var isEnabled = _IsEnabled(featureValue, feature);

                if (requiresAll)
                {
                    if (!isEnabled)
                    {
                        var error = FeatureErrors
                            .FeatureCurrentlyNotAvailable()
                            .WithParam("Type", "And")
                            .WithParam("FeatureNames", _Names(features));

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
                .WithParam("FeatureNames", _Names(features));

            throw Error.Conflict(orError);
        }

        /// <summary>Stores a value through one provider, also when it equals the inherited value.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="feature">The feature to write.</param>
        /// <param name="value">The value. A <see langword="null"/> clears the stored value, so the scope inherits again.</param>
        /// <param name="providerName">The provider to write the value to.</param>
        /// <param name="providerKey">The provider-specific key (e.g., tenant ID or edition ID).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined, the provider is not registered, or the provider is read-only.</exception>
        public Task SetAndCommitAsync<T>(
            Feature<T> feature,
            T value,
            string providerName,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(feature);

            var values = new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [feature.Name] = StoredValueText.Write(value, StorageJson.For(featureManager)),
            };

            return featureManager.SetAndCommitAsync(values, providerName, providerKey, cancellationToken);
        }

        /// <summary>Removes the value one provider stores, so the scope inherits again.</summary>
        /// <param name="feature">The feature to clear.</param>
        /// <param name="providerName">The provider that stores the value.</param>
        /// <param name="providerKey">The provider-specific key (e.g., tenant ID or edition ID).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined, the provider is not registered, or the provider is read-only.</exception>
        public Task UnsetAndCommitAsync(
            Feature feature,
            string providerName,
            string? providerKey,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(feature);

            var values = new Dictionary<string, string?>(StringComparer.Ordinal) { [feature.Name] = null };

            return featureManager.SetAndCommitAsync(values, providerName, providerKey, cancellationToken);
        }

        /// <summary>Grants a feature by setting its value to <c>"true"</c> for the given provider and key.</summary>
        /// <param name="feature">The feature to change.</param>
        /// <param name="providerName">The provider to write the value to.</param>
        /// <param name="providerKey">The provider-specific key (e.g., tenant ID or edition ID).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined, the provider is not registered, or the provider is read-only.</exception>
        public Task GrantAndCommitAsync(
            Feature<bool> feature,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            return featureManager.SetAndCommitAsync(feature, value: true, providerName, providerKey, cancellationToken);
        }

        /// <summary>Grants several features as one batch by setting each value to <c>"true"</c> for the given provider and key.</summary>
        /// <param name="features">The features to grant. Duplicate names fold into one entry.</param>
        /// <param name="providerName">The provider to write the values to.</param>
        /// <param name="providerKey">The provider-specific key (e.g., tenant ID or edition ID).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="features"/>, any element of <paramref name="features"/>, or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined, the provider is not registered, or the provider is read-only.</exception>
        public Task GrantAndCommitAsync(
            IReadOnlyCollection<Feature<bool>> features,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(features);

            var values = new Dictionary<string, string?>(features.Count, StringComparer.Ordinal);

            foreach (var feature in features)
            {
                Argument.IsNotNull(feature);
                values[feature.Name] = "true";
            }

            return featureManager.SetAndCommitAsync(values, providerName, providerKey, cancellationToken);
        }

        /// <summary>Revokes a feature by setting its value to <c>"false"</c> for the given provider and key.</summary>
        /// <param name="feature">The feature to change.</param>
        /// <param name="providerName">The provider to write the value to.</param>
        /// <param name="providerKey">The provider-specific key (e.g., tenant ID or edition ID).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined, the provider is not registered, or the provider is read-only.</exception>
        public Task RevokeAndCommitAsync(
            Feature<bool> feature,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            return featureManager.SetAndCommitAsync(
                feature,
                value: false,
                providerName,
                providerKey,
                cancellationToken
            );
        }

        /// <summary>Revokes several features as one batch by setting each value to <c>"false"</c> for the given provider and key.</summary>
        /// <param name="features">The features to revoke. Duplicate names fold into one entry.</param>
        /// <param name="providerName">The provider to write the values to.</param>
        /// <param name="providerKey">The provider-specific key (e.g., tenant ID or edition ID).</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="features"/>, any element of <paramref name="features"/>, or <paramref name="providerName"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined, the provider is not registered, or the provider is read-only.</exception>
        public Task RevokeAndCommitAsync(
            IReadOnlyCollection<Feature<bool>> features,
            string providerName,
            string providerKey,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(features);

            var values = new Dictionary<string, string?>(features.Count, StringComparer.Ordinal);

            foreach (var feature in features)
            {
                Argument.IsNotNull(feature);
                values[feature.Name] = "false";
            }

            return featureManager.SetAndCommitAsync(values, providerName, providerKey, cancellationToken);
        }

        internal async Task<T> ReadTypedAsync<T>(
            Feature<T> feature,
            string? providerName,
            string? providerKey,
            CancellationToken cancellationToken
        )
        {
            Argument.IsNotNull(feature);

            var options = StorageJson.For(featureManager);
            var stored = await featureManager
                .GetValueAsync(feature, providerName, providerKey, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (StoredValueText.TryRead(stored.Value, options, "feature", feature.Name, out T? value))
            {
                return value!;
            }

            // A stored text that is blank stops the walk above its default.
            var declared = await featureManager
                .GetValueAsync(
                    feature,
                    FeatureValueProviderNames.DefaultValue,
                    providerKey: null,
                    fallback: false,
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (StoredValueText.TryRead(declared.Value, options, "feature", feature.Name, out value))
            {
                return value!;
            }

            // Only a nullable T can be defined with no default, and its null is the value.
            return default(T) is null
                ? value!
                : throw new InvalidOperationException(
                    $"The feature '{feature.Name}' has no stored value and no default it may use. "
                        + $"Define it with a default value, and list '{FeatureValueProviderNames.DefaultValue}' when the definition limits its providers."
                );
        }
    }

    private static string[] _Names(IReadOnlyCollection<Feature<bool>> features)
    {
        return [.. features.Select(feature => feature.Name)];
    }
}
