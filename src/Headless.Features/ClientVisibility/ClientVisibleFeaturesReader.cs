// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.MultiTenancy;

namespace Headless.Features;

/// <summary>Default <see cref="IClientVisibleFeaturesReader"/>.</summary>
internal sealed class ClientVisibleFeaturesReader(
    IFeatureDefinitionManager definitionManager,
    IFeatureManager featureManager,
    ICurrentTenant currentTenant,
    // Optional: only Headless.Api.ServiceDefaults registers an accessor. A host without one has no ambient
    // principal for the edition value provider to read, so there is nothing to switch.
    ICurrentPrincipalAccessor? principalAccessor = null
) : IClientVisibleFeaturesReader
{
    public async Task<IReadOnlyDictionary<string, string?>> GetAsync(
        PrincipalContext context,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(context);

        // The value providers read the ambient tenant and principal, so resolve under the context's identity.
        using var principalScope = principalAccessor?.Change(context.Principal);
        using var tenantScope = currentTenant.Change(context.TenantId);

        var definitions = await definitionManager.GetFeaturesAsync(cancellationToken).ConfigureAwait(false);
        var features = definitions
            .Where(definition => definition.IsVisibleToClients)
            .Select(definition => (Feature)Feature.FromRuntimeName<string>(definition.Name))
            .ToArray();

        var values = await featureManager.GetAllAsync(features, cancellationToken).ConfigureAwait(false);

        return values.ToDictionary(pair => pair.Key, pair => pair.Value.Value, StringComparer.Ordinal);
    }
}

/// <summary>
/// Reads the effective values of every feature whose definition is
/// <see cref="FeatureDefinition.IsVisibleToClients"/>, for example to include in the configuration an
/// application returns to its front end.
/// </summary>
[PublicAPI]
public interface IClientVisibleFeaturesReader
{
    /// <summary>Resolves the client-visible feature values for the principal and tenant in <paramref name="context"/>.</summary>
    /// <param name="context">The principal and tenant to resolve the values for.</param>
    /// <param name="cancellationToken">The abort token.</param>
    /// <returns>
    /// The effective value of each client-visible feature, keyed by feature name. A feature with no value maps to
    /// <see langword="null"/>.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="context"/> is <see langword="null"/>.</exception>
    Task<IReadOnlyDictionary<string, string?>> GetAsync(
        PrincipalContext context,
        CancellationToken cancellationToken = default
    );
}
