// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Features;

/// <summary>Extension members on <see cref="IFeatureManager"/> scoped to the tenant provider.</summary>
[PublicAPI]
public static class TenantFeatureManagerExtensions
{
    extension(IFeatureManager featureManager)
    {
        /// <summary>Gets the tenant-scoped value of the feature with the given <paramref name="name"/>.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="tenantId">The tenant identifier used as the provider key.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers if the tenant provider has no value.</param>
        /// <returns>A <see cref="FeatureValue"/> from the <c>Tenant</c> provider.</returns>
        public Task<FeatureValue> GetForTenantAsync(string name, string tenantId, bool fallback = true)
        {
            return featureManager.GetAsync(name, FeatureValueProviderNames.Tenant, tenantId, fallback);
        }

        /// <summary>Gets all feature values scoped to the given tenant.</summary>
        /// <param name="tenantId">The tenant identifier used as the provider key.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers when the tenant provider has no value.</param>
        /// <returns>A read-only list of <see cref="FeatureValue"/> instances for the given tenant.</returns>
        public Task<IReadOnlyList<FeatureValue>> GetAllForTenantAsync(string tenantId, bool fallback = true)
        {
            return featureManager.GetAllAsync(FeatureValueProviderNames.Tenant, tenantId, fallback);
        }

        /// <summary>Gets the values of a named set of features scoped to the given tenant.</summary>
        /// <param name="featureNames">The feature names to resolve. Duplicate names resolve once.</param>
        /// <param name="tenantId">The tenant identifier used as the provider key.</param>
        /// <param name="fallback">When <see langword="true"/>, falls back to other providers when the tenant provider has no value.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <returns>A read-only list of <see cref="FeatureValue"/> instances for the requested features that resolved.</returns>
        public Task<IReadOnlyList<FeatureValue>> GetAllForTenantAsync(
            IReadOnlyCollection<string> featureNames,
            string tenantId,
            bool fallback = true,
            CancellationToken cancellationToken = default
        )
        {
            return featureManager.GetAllAsync(
                featureNames,
                FeatureValueProviderNames.Tenant,
                tenantId,
                fallback,
                cancellationToken
            );
        }

        /// <summary>Sets the value of a feature for the given tenant.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="value">The value to store, or <see langword="null"/> to clear it.</param>
        /// <param name="tenantId">The tenant identifier used as the provider key.</param>
        /// <param name="forceToSet">When <see langword="false"/> and <paramref name="value"/> matches the fallback value, the write is skipped.</param>
        public Task SetForTenantAsync(string name, string? value, string tenantId, bool forceToSet = false)
        {
            return featureManager.SetAsync(name, value, FeatureValueProviderNames.Tenant, tenantId, forceToSet);
        }

        /// <summary>Sets several feature values for the given tenant as one batch, announced in one <see cref="FeatureChangedMessage"/>.</summary>
        /// <param name="values">The values keyed by feature name. A <see langword="null"/> value clears that feature.</param>
        /// <param name="tenantId">The tenant identifier used as the provider key.</param>
        /// <param name="forceToSet">When <see langword="false"/>, a value that matches its fallback value is cleared instead of stored.</param>
        /// <param name="cancellationToken">The abort token.</param>
        public Task SetAllForTenantAsync(
            IReadOnlyDictionary<string, string?> values,
            string tenantId,
            bool forceToSet = false,
            CancellationToken cancellationToken = default
        )
        {
            return featureManager.SetAsync(
                values,
                FeatureValueProviderNames.Tenant,
                tenantId,
                forceToSet,
                cancellationToken
            );
        }

        /// <summary>Deletes all feature values stored for the given tenant.</summary>
        /// <param name="tenantId">The tenant identifier whose feature values should be deleted.</param>
        /// <param name="cancellationToken">The abort token.</param>
        public Task DeleteForTenantAsync(string tenantId, CancellationToken cancellationToken = default)
        {
            return featureManager.DeleteAsync(FeatureValueProviderNames.Tenant, tenantId, cancellationToken);
        }

        /// <summary>Grants a feature to a tenant by setting its value to <see langword="true"/>.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="tenantId">The tenant identifier to grant the feature to.</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined or the Tenant provider is read-only.</exception>
        public Task GrantToTenantAsync(string name, string tenantId)
        {
            return featureManager.GrantAsync(name, FeatureValueProviderNames.Tenant, tenantId);
        }

        /// <summary>Grants several features to a tenant as one batch by setting each value to <c>"true"</c>.</summary>
        /// <param name="names">The feature names to grant.</param>
        /// <param name="tenantId">The tenant identifier to grant the features to.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="names"/> or any element of <paramref name="names"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined or the Tenant provider is read-only.</exception>
        public Task GrantToTenantAsync(
            IReadOnlyCollection<string> names,
            string tenantId,
            CancellationToken cancellationToken = default
        )
        {
            return featureManager.GrantAsync(names, FeatureValueProviderNames.Tenant, tenantId, cancellationToken);
        }

        /// <summary>Revokes a feature from a tenant by setting its value to <see langword="false"/>.</summary>
        /// <param name="name">The feature name.</param>
        /// <param name="tenantId">The tenant identifier to revoke the feature from.</param>
        /// <exception cref="ArgumentNullException"><paramref name="name"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">The feature is not defined or the Tenant provider is read-only.</exception>
        public Task RevokeFromTenantAsync(string name, string tenantId)
        {
            return featureManager.RevokeAsync(name, FeatureValueProviderNames.Tenant, tenantId);
        }

        /// <summary>Revokes several features from a tenant as one batch by setting each value to <c>"false"</c>.</summary>
        /// <param name="names">The feature names to revoke.</param>
        /// <param name="tenantId">The tenant identifier to revoke the features from.</param>
        /// <param name="cancellationToken">The abort token.</param>
        /// <exception cref="ArgumentNullException"><paramref name="names"/> or any element of <paramref name="names"/> is <see langword="null"/>.</exception>
        /// <exception cref="Headless.Primitives.ConflictException">A feature is not defined or the Tenant provider is read-only.</exception>
        public Task RevokeFromTenantAsync(
            IReadOnlyCollection<string> names,
            string tenantId,
            CancellationToken cancellationToken = default
        )
        {
            return featureManager.RevokeAsync(names, FeatureValueProviderNames.Tenant, tenantId, cancellationToken);
        }
    }
}
