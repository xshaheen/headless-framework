// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Claims;
using Headless.Context;
using Headless.MultiTenancy;

namespace Headless.Features;

/// <summary>
/// Feature value provider that resolves values scoped to the edition of the ambient tenant: the edition claim on the
/// current <see cref="ClaimsPrincipal"/> when the principal belongs to that tenant, otherwise the registered
/// <see cref="ITenantEditionResolver"/>.
/// </summary>
/// <remarks>
/// The claim describes the caller's own tenant. It is not used for a tenant the feature manager switched to on the
/// caller's behalf (for example <c>GetForTenantAsync</c> from a host administrator), and a job or message consumer that
/// restores only the tenant, or a host that registers no <see cref="ICurrentPrincipalAccessor"/>, has no principal at
/// all. All of them resolve through <see cref="ITenantEditionResolver"/>; without one registered, they see no edition
/// value.
/// </remarks>
public sealed class EditionFeatureValueProvider(
    IFeatureValueStore store,
    ICurrentTenant currentTenant,
    // Optional: only Headless.Api.ServiceDefaults registers an accessor. A host without one, such as a worker, has no
    // ambient principal to read an edition claim from, so the edition comes from the resolver alone.
    ICurrentPrincipalAccessor? principalAccessor = null,
    ITenantEditionResolver? editionResolver = null
) : StoreFeatureValueProvider(store)
{
    /// <summary>The well-known name used to identify this provider in the provider chain.</summary>
    public const string ProviderName = FeatureValueProviderNames.Edition;

    /// <inheritdoc/>
    public override string Name => ProviderName;

    internal override bool RequiresProviderKey => true;

    private protected override string MissingProviderKeyMessage =>
        "No edition is active for the current scope. Pass the edition id as the provider key.";

    /// <summary>
    /// Returns the feature value for the ambient tenant's edition. Returns <see langword="null"/> when no edition
    /// resolves for it.
    /// </summary>
    /// <param name="feature">The feature definition to look up.</param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <returns>The stored string value for the edition, or <see langword="null"/> if not set or no edition is active.</returns>
    public async Task<string?> GetOrDefaultAsync(
        FeatureDefinition feature,
        CancellationToken cancellationToken = default
    )
    {
        var edition = await _ResolveCurrentEditionAsync(cancellationToken).ConfigureAwait(false);

        if (edition is null)
        {
            return null;
        }

        return await Store.GetOrDefaultAsync(feature.Name, Name, edition, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns <paramref name="providerKey"/> when it is non-null; otherwise the edition of the ambient tenant.
    /// </summary>
    /// <param name="providerKey">The explicit provider key supplied by the caller, or <see langword="null"/> to resolve from the ambient tenant.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The edition identifier to use in store operations, or <see langword="null"/> when none is available.</returns>
    protected override async ValueTask<string?> NormalizeProviderKeyAsync(
        string? providerKey,
        CancellationToken cancellationToken
    )
    {
        if (providerKey is not null)
        {
            return providerKey;
        }

        return await _ResolveCurrentEditionAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves the ambient tenant's edition from the principal or the resolver, or <see langword="null"/> when neither
    /// supplies one.
    /// </summary>
    private async ValueTask<string?> _ResolveCurrentEditionAsync(CancellationToken cancellationToken)
    {
        var tenantId = currentTenant.Id;

        return _TryResolveCurrentEdition(tenantId, out var editionId)
            ? editionId
            : await editionResolver!.GetEditionIdAsync(tenantId!, cancellationToken).ConfigureAwait(false);
    }

    internal bool TryResolveLocalKey(string? providerKey, out string? resolvedKey)
    {
        if (providerKey is not null)
        {
            resolvedKey = providerKey;
            return true;
        }

        return _TryResolveCurrentEdition(currentTenant.Id, out resolvedKey);
    }

    /// <summary>Resolves the edition without asking the resolver; <see langword="false"/> when only the resolver can tell.</summary>
    private bool _TryResolveCurrentEdition(string? tenantId, out string? editionId)
    {
        var principal = principalAccessor?.Principal;
        editionId = null;

        if (
            principal is not null
            && (tenantId is null || !string.Equals(FeatureTenantSwitch.SwitchedTo, tenantId, StringComparison.Ordinal))
        )
        {
            string? matchedEdition = null;
            string? unscopedEdition = null;
            var hasConflictingTenant = false;

            foreach (var identity in principal.Identities)
            {
                if (!identity.IsAuthenticated)
                {
                    continue;
                }

                var identityTenant = identity.GetTenantId();

                if (identityTenant is null)
                {
                    unscopedEdition ??= identity.GetEditionId();
                }
                else if (string.Equals(identityTenant, tenantId, StringComparison.Ordinal))
                {
                    matchedEdition ??= identity.GetEditionId();
                }
                else
                {
                    hasConflictingTenant = true;
                }
            }

            editionId = matchedEdition ?? (hasConflictingTenant ? null : unscopedEdition);
        }

        return editionId is not null || tenantId is null || editionResolver is null;
    }
}
