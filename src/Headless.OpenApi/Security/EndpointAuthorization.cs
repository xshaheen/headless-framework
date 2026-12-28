// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>Resolves one policy for the security requirements, responses and tenant examples of an operation.</summary>
internal static class EndpointAuthorization
{
    private const string _PolicyKey = "Headless:AuthorizationPolicy";

    public static async Task<AuthorizationPolicy?> ResolveAsync(ApiDescription description, IServiceProvider services)
    {
        var metadata = description.GetEndpointMetadata();
        if (metadata.OfType<IAllowAnonymous>().Any())
        {
            return null;
        }

        // An app can generate a document without registering authorization services.
        var provider = services.GetService<IAuthorizationPolicyProvider>()
            ?? new DefaultAuthorizationPolicyProvider(services.GetRequiredService<IOptions<AuthorizationOptions>>());
        // The call the authorization middleware makes, so the document shows the policy the endpoint enforces.
        var policy = await AuthorizationPolicy.CombineAsync(provider, metadata).ConfigureAwait(false);

        // MVC filters run separately, so they cannot suppress the middleware's default or fallback policy.
        // AuthorizeFilter skips all MVC AuthorizeFilters whenever any IAllowAnonymousFilter is present regardless of order.
        AuthorizationPolicyBuilder? combined = null;
        var filters = description.ActionDescriptor.FilterDescriptors;
        if (!filters.Any(descriptor => descriptor.Filter is IAllowAnonymousFilter))
        {
            for (var i = filters.Count - 1; i >= 0; --i)
            {
                if (filters[i].Filter is not AuthorizeFilter filter)
                {
                    continue;
                }

                var filterPolicy = filter.Policy;
                if (filterPolicy is null && filter.AuthorizeData is { } authorizeData)
                {
                    filterPolicy = await AuthorizationPolicy
                        .CombineAsync(filter.PolicyProvider ?? provider, authorizeData)
                        .ConfigureAwait(false);
                }

                if (filterPolicy is not null)
                {
                    (combined ??= new AuthorizationPolicyBuilder()).Combine(filterPolicy);
                }
            }
        }

        if (combined is null)
        {
            return policy;
        }

        if (policy is not null)
        {
            combined.Combine(policy);
        }

        return combined.Build();
    }

    // API Explorer shares descriptions across documents. Keep dynamic provider results on this operation only.
    public static void SetPolicy(OpenApiOperation operation, AuthorizationPolicy policy)
    {
        (operation.Metadata ??= new Dictionary<string, object>(StringComparer.Ordinal))[_PolicyKey] = policy;
    }

    public static AuthorizationPolicy? GetPolicy(OpenApiOperation operation)
    {
        return operation.Metadata?.TryGetValue(_PolicyKey, out var policy) == true ? (AuthorizationPolicy)policy : null;
    }

    public static bool CanForbid(ApiDescription description, OpenApiOperation operation)
    {
        var metadata = description.GetEndpointMetadata();
        if (metadata.OfType<IAllowAnonymous>().Any())
        {
            return false;
        }

        if (
            metadata.OfType<IAuthorizeData>().Any(data => data.Policy is not null || data.Roles is not null)
            || RequiresTenant(description, operation)
        )
        {
            return true;
        }

        if (GetPolicy(operation) is not { } policy)
        {
            return false;
        }

        var featureChecksDisabled = policy.Requirements.Any(requirement =>
            string.Equals(
                requirement.GetType().FullName,
                "Headless.Features.FeatureCheckDisabledRequirement",
                StringComparison.Ordinal
            )
        );

        // Any requirement beyond authentication-only (DenyAnonymous), TenantRequirement (handled above), and
        // disabled feature checks can refuse an authenticated caller with 403.
        return policy.Requirements.Any(requirement =>
            requirement is not (DenyAnonymousAuthorizationRequirement or TenantRequirement)
            && !string.Equals(
                requirement.GetType().FullName,
                "Headless.Features.FeatureCheckDisabledRequirement",
                StringComparison.Ordinal
            )
            && (
                !featureChecksDisabled
                || !string.Equals(
                    requirement.GetType().FullName,
                    "Headless.Features.FeatureRequirement",
                    StringComparison.Ordinal
                )
            )
        );
    }

    public static bool RequiresTenant(ApiDescription description, OpenApiOperation operation)
    {
        var metadata = description.GetEndpointMetadata();
        if (metadata.OfType<IAllowAnonymous>().Any())
        {
            return false;
        }

        // The later of the two attributes wins, as it does in TenantRequirementHandler.
        return metadata.LastOrDefault(item => item is RequireTenantAttribute or AllowMissingTenantAttribute) switch
        {
            RequireTenantAttribute => true,
            AllowMissingTenantAttribute => false,
            _ => GetPolicy(operation)?.Requirements.OfType<TenantRequirement>().Any() == true,
        };
    }

    /// <summary>The roles named by the endpoint's authorization data, offered as security requirement scopes.</summary>
    public static List<string> GetRoles(ApiDescription description)
    {
        return
        [
            .. description
                .GetEndpointMetadata()
                .OfType<IAuthorizeData>()
                .Where(data => data.Roles is not null)
                .SelectMany(data =>
                    data.Roles!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                )
                .Distinct(StringComparer.Ordinal),
        ];
    }
}
