// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;

namespace Headless.Api;

internal static class EndpointRequirementExtensions
{
    /// <summary>
    /// Requires <paramref name="requirements"/> beside the policy the endpoint names, or beside the app's default policy when
    /// it names none.
    /// </summary>
    public static TBuilder RequireBesidePolicy<TBuilder>(
        this TBuilder builder,
        params IReadOnlyList<IAuthorizationRequirement> requirements
    )
        where TBuilder : IEndpointConventionBuilder
    {
        // Endpoint metadata that is an AuthorizationPolicy makes ASP.NET Core skip the app's default policy, and with it a
        // tenant or account requirement. Requirement data adds to whichever policy applies.
        builder.WithMetadata(new RequirementData(requirements));

        // The default policy needs authorization data to apply. Beside a named policy that data would merge the default
        // policy in, and accept the credentials of its authentication schemes too. So this runs after every other
        // convention, whatever order they were called in.
        builder.Finally(static endpoint =>
        {
            if (!endpoint.Metadata.Any(static metadata => metadata is IAuthorizeData))
            {
                endpoint.Metadata.Add(new AuthorizeAttribute());
            }
        });

        return builder;
    }

    private sealed class RequirementData(IReadOnlyList<IAuthorizationRequirement> requirements)
        : IAuthorizationRequirementData
    {
        public IEnumerable<IAuthorizationRequirement> GetRequirements() => requirements;

        public override string ToString() => $"Requires: {string.Join(", ", requirements)}";
    }
}
