// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Features;

/// <summary>Extension members on <see cref="IFeatureManager"/> scoped to the tenant provider.</summary>
[PublicAPI]
public static class TenantFeatureManagerExtensions
{
    extension(IFeatureManager featureManager)
    {
        /// <summary>Reads the value in effect for one tenant, whoever the current tenant is.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="feature">The feature to read.</param>
        /// <param name="tenantId">The tenant id.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>The stored value, or what the tenant inherits, or the default the feature was defined with.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> or <paramref name="tenantId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined.</exception>
        /// <exception cref="InvalidOperationException">The stored text is not a <typeparamref name="T"/>.</exception>
        public Task<T> GetForTenantAsync<T>(
            Feature<T> feature,
            string tenantId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(tenantId);

            return featureManager.ReadTypedAsync(
                feature,
                FeatureValueProviderNames.Tenant,
                tenantId,
                cancellationToken
            );
        }

        /// <summary>Gets all feature values scoped to the given tenant.</summary>
        /// <param name="tenantId">The tenant identifier used as the provider key.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers when the tenant provider has no value.</param>
        /// <returns>A read-only list of <see cref="FeatureValue"/> instances for the given tenant.</returns>
        public Task<IReadOnlyList<FeatureValue>> GetAllForTenantAsync(
            string tenantId,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(tenantId);

            return featureManager.GetAllAsync(FeatureValueProviderNames.Tenant, tenantId, fallback, cancellationToken);
        }

        /// <summary>Gets the values of a set of features scoped to the given tenant.</summary>
        /// <param name="features">The features to resolve. Duplicate names resolve once.</param>
        /// <param name="tenantId">The tenant identifier used as the provider key.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers when the tenant provider has no value.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>A read-only list of <see cref="FeatureValue"/> instances for the requested features that resolved.</returns>
        public Task<IReadOnlyList<FeatureValue>> GetAllForTenantAsync(
            IReadOnlyCollection<Feature> features,
            string tenantId,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(tenantId);

            return featureManager.GetAllAsync(
                features,
                FeatureValueProviderNames.Tenant,
                tenantId,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Stores a value for one tenant, also when it equals the inherited value.</summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="feature">The feature to write.</param>
        /// <param name="value">The value. A <see langword="null"/> clears the stored value, so the tenant inherits again.</param>
        /// <param name="tenantId">The tenant id.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> or <paramref name="tenantId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined, or the Tenant provider is not registered or is read-only.</exception>
        public Task SetForTenantAndCommitAsync<T>(
            Feature<T> feature,
            T value,
            string tenantId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(tenantId);

            return featureManager.SetAndCommitAsync(
                feature,
                value,
                FeatureValueProviderNames.Tenant,
                tenantId,
                cancellationToken
            );
        }

        /// <summary>Removes the value stored for one tenant, so the tenant inherits again.</summary>
        /// <param name="feature">The feature to clear.</param>
        /// <param name="tenantId">The tenant id.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> or <paramref name="tenantId"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined.</exception>
        public Task UnsetForTenantAndCommitAsync(
            Feature feature,
            string tenantId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(tenantId);

            return featureManager.UnsetAndCommitAsync(
                feature,
                FeatureValueProviderNames.Tenant,
                tenantId,
                cancellationToken
            );
        }

        /// <summary>Sets several feature values for the given tenant as one batch, announced in one <see cref="FeatureChangedMessage"/>.</summary>
        /// <param name="values">The values as stored text, keyed by feature name. A <see langword="null"/> value clears that feature.</param>
        /// <param name="tenantId">The tenant identifier used as the provider key.</param>
        /// <param name="cancellationToken">The abort token.</param>
        public Task SetAllForTenantAndCommitAsync(
            IReadOnlyDictionary<string, string?> values,
            string tenantId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(tenantId);

            return featureManager.SetAndCommitAsync(
                values,
                FeatureValueProviderNames.Tenant,
                tenantId,
                cancellationToken
            );
        }

        /// <summary>Deletes all feature values stored for the given tenant.</summary>
        /// <param name="tenantId">The tenant identifier whose feature values should be deleted.</param>
        /// <param name="cancellationToken">The abort token.</param>
        public Task DeleteForTenantAndCommitAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            Argument.IsNotNull(tenantId);

            return featureManager.DeleteAndCommitAsync(FeatureValueProviderNames.Tenant, tenantId, cancellationToken);
        }

        /// <summary>Grants a feature to a tenant by setting its value to <see langword="true"/>.</summary>
        /// <param name="feature">The feature to change.</param>
        /// <param name="tenantId">The tenant identifier to grant the feature to.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined or the Tenant provider is read-only.</exception>
        public Task GrantToTenantAndCommitAsync(
            Feature<bool> feature,
            string tenantId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(tenantId);

            return featureManager.SetAndCommitAsync(
                feature,
                value: true,
                FeatureValueProviderNames.Tenant,
                tenantId,
                cancellationToken
            );
        }

        /// <summary>Grants several features to a tenant as one batch by setting each value to <c>"true"</c>.</summary>
        /// <param name="features">The features to grant.</param>
        /// <param name="tenantId">The tenant identifier to grant the features to.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="features"/> or any element of <paramref name="features"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined or the Tenant provider is read-only.</exception>
        public Task GrantToTenantAndCommitAsync(
            IReadOnlyCollection<Feature<bool>> features,
            string tenantId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(tenantId);

            return featureManager.SetAndCommitAsync(
                FeatureManagerExtensions.ToStoredValues(features, isGranted: true),
                FeatureValueProviderNames.Tenant,
                tenantId,
                cancellationToken
            );
        }

        /// <summary>Revokes a feature from a tenant by setting its value to <see langword="false"/>.</summary>
        /// <param name="feature">The feature to change.</param>
        /// <param name="tenantId">The tenant identifier to revoke the feature from.</param>
        /// <exception cref="ArgumentNullException"><paramref name="feature"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined or the Tenant provider is read-only.</exception>
        public Task RevokeFromTenantAndCommitAsync(
            Feature<bool> feature,
            string tenantId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(tenantId);

            return featureManager.SetAndCommitAsync(
                feature,
                value: false,
                FeatureValueProviderNames.Tenant,
                tenantId,
                cancellationToken
            );
        }

        /// <summary>Revokes several features from a tenant as one batch by setting each value to <c>"false"</c>.</summary>
        /// <param name="features">The features to revoke.</param>
        /// <param name="tenantId">The tenant identifier to revoke the features from.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="features"/> or any element of <paramref name="features"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined or the Tenant provider is read-only.</exception>
        public Task RevokeFromTenantAndCommitAsync(
            IReadOnlyCollection<Feature<bool>> features,
            string tenantId,
            CancellationToken cancellationToken = default
        )
        {
            Argument.IsNotNull(tenantId);

            return featureManager.SetAndCommitAsync(
                FeatureManagerExtensions.ToStoredValues(features, isGranted: false),
                FeatureValueProviderNames.Tenant,
                tenantId,
                cancellationToken
            );
        }
    }
}
