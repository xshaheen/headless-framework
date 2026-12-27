// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Features;

/// <summary>Extension members on <see cref="IFeatureManager"/> scoped to the edition provider.</summary>
[PublicAPI]
public static class EditionFeatureManagerExtensions
{
    extension(IFeatureManager featureManager)
    {
        /// <summary>Gets the edition-scoped value of the feature with the given <paramref name="name"/>.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="editionId">The edition identifier used as the provider key.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers if the edition provider has no value.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>A <see cref="FeatureValue"/> from the <c>Edition</c> provider.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="editionId"/> is <see langword="null"/>.</exception>
        public Task<FeatureValue> GetForEditionAsync(
            string name,
            string editionId,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.GetAsync(
                name,
                FeatureValueProviderNames.Edition,
                editionId,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Gets all feature values scoped to the given edition.</summary>
        /// <param name="editionId">The edition identifier used as the provider key.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers when the edition provider has no value.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>A read-only list of <see cref="FeatureValue"/> instances for the given edition.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="editionId"/> is <see langword="null"/>.</exception>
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

        /// <summary>Gets the values of a named set of features scoped to the given edition.</summary>
        /// <param name="featureNames">The feature names to resolve. Duplicate names resolve once.</param>
        /// <param name="editionId">The edition identifier used as the provider key.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers when the edition provider has no value.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>A read-only list of <see cref="FeatureValue"/> instances for the requested features that resolved.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="editionId"/> is <see langword="null"/>.</exception>
        public Task<IReadOnlyList<FeatureValue>> GetAllForEditionAsync(
            IReadOnlyCollection<string> featureNames,
            string editionId,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.GetAllAsync(
                featureNames,
                FeatureValueProviderNames.Edition,
                editionId,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Deletes all feature values stored for the given edition.</summary>
        /// <param name="editionId">The edition identifier whose feature values should be deleted.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="editionId"/> is <see langword="null"/>.</exception>
        public Task DeleteForEditionAsync(string editionId, CancellationToken cancellationToken = default)
        {
            Argument.IsNotNull(editionId);

            return featureManager.DeleteAsync(FeatureValueProviderNames.Edition, editionId, cancellationToken);
        }

        /// <summary>Sets the value of a feature for the given edition.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="value">The value to store, or <see langword="null"/> to clear it.</param>
        /// <param name="editionId">The edition identifier used as the provider key.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="editionId"/> is <see langword="null"/>.</exception>
        public Task SetForEditionAsync(
            string name,
            string? value,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.SetAsync(
                name,
                value,
                FeatureValueProviderNames.Edition,
                editionId,
                cancellationToken
            );
        }

        /// <summary>Sets several feature values for the given edition as one batch, announced in one <see cref="FeatureChangedMessage"/>.</summary>
        /// <param name="values">The values keyed by feature name. A <see langword="null"/> value clears that feature.</param>
        /// <param name="editionId">The edition identifier used as the provider key.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="editionId"/> is <see langword="null"/>.</exception>
        public Task SetAllForEditionAsync(
            IReadOnlyDictionary<string, string?> values,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.SetAsync(values, FeatureValueProviderNames.Edition, editionId, cancellationToken);
        }

        /// <summary>Grants a feature to an edition by setting its value to <see langword="true"/>.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="editionId">The edition identifier to grant the feature to.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="editionId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined or the Edition provider is read-only.</exception>
        public Task GrantToEditionAsync(string name, string editionId, CancellationToken cancellationToken = default)
        {
            Argument.IsNotNull(editionId);

            return featureManager.GrantAsync(name, FeatureValueProviderNames.Edition, editionId, cancellationToken);
        }

        /// <summary>Grants several features to an edition as one batch by setting each value to <c>"true"</c>.</summary>
        /// <param name="names">The feature names to grant.</param>
        /// <param name="editionId">The edition identifier to grant the features to.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="names"/>, any element of <paramref name="names"/>, or <paramref name="editionId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined or the Edition provider is read-only.</exception>
        public Task GrantToEditionAsync(
            IReadOnlyCollection<string> names,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.GrantAsync(names, FeatureValueProviderNames.Edition, editionId, cancellationToken);
        }

        /// <summary>Revokes a feature from an edition by setting its value to <see langword="false"/>.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="editionId">The edition identifier to revoke the feature from.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="editionId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined or the Edition provider is read-only.</exception>
        public Task RevokeFromEditionAsync(string name, string editionId, CancellationToken cancellationToken = default)
        {
            Argument.IsNotNull(editionId);

            return featureManager.RevokeAsync(name, FeatureValueProviderNames.Edition, editionId, cancellationToken);
        }

        /// <summary>Revokes several features from an edition as one batch by setting each value to <c>"false"</c>.</summary>
        /// <param name="names">The feature names to revoke.</param>
        /// <param name="editionId">The edition identifier to revoke the features from.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="names"/>, any element of <paramref name="names"/>, or <paramref name="editionId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined or the Edition provider is read-only.</exception>
        public Task RevokeFromEditionAsync(
            IReadOnlyCollection<string> names,
            string editionId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(editionId);

            return featureManager.RevokeAsync(names, FeatureValueProviderNames.Edition, editionId, cancellationToken);
        }
    }
}
