// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Features;

/// <summary>Extension members on <see cref="IFeatureManager"/> scoped to the edition provider.</summary>
[PublicAPI]
public static class EditionFeatureManagerExtensions
{
    extension(IFeatureManager featureManager)
    {
        /// <summary>Reads the value in effect for one edition, whoever the current tenant is.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="feature">The feature to read.</param>
        /// <param name="editionId">The edition id.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>The stored value, or what the edition inherits, or the default the feature was defined with.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> or <paramref name="editionId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined.</exception>
        /// <exception cref="InvalidOperationException">The stored text is not a <typeparamref name="T"/>.</exception>
        public Task<T> GetForEditionAsync<T>(
            Feature<T> feature,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.ReadTypedAsync(
                feature,
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken
            );
        }

        /// <summary>Gets all feature values scoped to the given edition.</summary>
        /// <param name="editionId">The edition identifier used as the provider key.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers when the edition provider has no value.</param>
        /// <returns>A read-only list of <see cref="FeatureValue"/> instances for the given edition.</returns>
        public Task<IReadOnlyList<FeatureValue>> GetAllForEditionAsync(
            string editionId,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.GetAllAsync(
                FeatureValueProviderNames.Edition,
                editionId,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Gets the values of a set of features scoped to the given edition.</summary>
        /// <param name="features">The features to resolve. Duplicate names resolve once.</param>
        /// <param name="editionId">The edition identifier used as the provider key.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers when the edition provider has no value.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>A read-only list of <see cref="FeatureValue"/> instances for the requested features that resolved.</returns>
        public Task<IReadOnlyList<FeatureValue>> GetAllForEditionAsync(
            IReadOnlyCollection<Feature> features,
            string editionId,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.GetAllAsync(
                features,
                FeatureValueProviderNames.Edition,
                editionId,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Deletes all feature values stored for the given edition.</summary>
        /// <param name="editionId">The edition identifier whose feature values should be deleted.</param>
        /// <param name="cancellationToken">The abort token.</param>
        public Task DeleteForEditionAndCommitAsync(string editionId, CancellationToken cancellationToken = default)
        {
            Argument.IsNotNull(editionId);

            return featureManager.DeleteAndCommitAsync(FeatureValueProviderNames.Edition, editionId, cancellationToken);
        }

        /// <summary>Stores a value for one edition, also when it equals the inherited value.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="feature">The feature to write.</param>
        /// <param name="value">The value. A <see langword="null"/> clears the stored value, so the edition inherits again.</param>
        /// <param name="editionId">The edition id.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> or <paramref name="editionId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined, or the Edition provider is not registered or is read-only.</exception>
        public Task SetForEditionAndCommitAsync<T>(
            Feature<T> feature,
            T value,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.SetAndCommitAsync(
                feature,
                value,
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken
            );
        }

        /// <summary>Removes the value stored for one edition, so the edition inherits again.</summary>
        /// <param name="feature">The feature to clear.</param>
        /// <param name="editionId">The edition id.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> or <paramref name="editionId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined.</exception>
        public Task UnsetForEditionAndCommitAsync(
            Feature feature,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.UnsetAndCommitAsync(
                feature,
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken
            );
        }

        /// <summary>Sets several feature values for the given edition as one batch, announced in one <see cref="FeatureChangedMessage"/>.</summary>
        /// <param name="values">The values as stored text, keyed by feature name. A <see langword="null"/> value clears that feature.</param>
        /// <param name="editionId">The edition identifier used as the provider key.</param>
        /// <param name="cancellationToken">The abort token.</param>
        public Task SetAllForEditionAndCommitAsync(
            IReadOnlyDictionary<string, string?> values,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.SetAndCommitAsync(
                values,
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken
            );
        }

        /// <summary>Grants a feature to an edition by setting its value to <see langword="true"/>.</summary>
        /// <param name="feature">The feature to change.</param>
        /// <param name="editionId">The edition identifier to grant the feature to.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined or the Edition provider is read-only.</exception>
        public Task GrantToEditionAndCommitAsync(
            Feature<bool> feature,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.SetAndCommitAsync(
                feature,
                value: true,
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken
            );
        }

        /// <summary>Grants several features to an edition as one batch by setting each value to <c>"true"</c>.</summary>
        /// <param name="features">The features to grant.</param>
        /// <param name="editionId">The edition identifier to grant the features to.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="features"/> or any element of <paramref name="features"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined or the Edition provider is read-only.</exception>
        public Task GrantToEditionAndCommitAsync(
            IReadOnlyCollection<Feature<bool>> features,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.SetAndCommitAsync(
                FeatureManagerExtensions.ToStoredValues(features, isGranted: true),
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken
            );
        }

        /// <summary>Revokes a feature from an edition by setting its value to <see langword="false"/>.</summary>
        /// <param name="feature">The feature to change.</param>
        /// <param name="editionId">The edition identifier to revoke the feature from.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined or the Edition provider is read-only.</exception>
        public Task RevokeFromEditionAndCommitAsync(
            Feature<bool> feature,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.SetAndCommitAsync(
                feature,
                value: false,
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken
            );
        }

        /// <summary>Revokes several features from an edition as one batch by setting each value to <c>"false"</c>.</summary>
        /// <param name="features">The features to revoke.</param>
        /// <param name="editionId">The edition identifier to revoke the features from.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="features"/> or any element of <paramref name="features"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined or the Edition provider is read-only.</exception>
        public Task RevokeFromEditionAndCommitAsync(
            IReadOnlyCollection<Feature<bool>> features,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.SetAndCommitAsync(
                FeatureManagerExtensions.ToStoredValues(features, isGranted: false),
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken
            );
        }
    }
}
