// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>The answer an endpoint gives in a host environment its <see cref="IEnvironmentRestrictionMetadata"/> excludes.</summary>
internal static class EnvironmentRestriction
{
    /// <summary>Writes the 404 problem an endpoint answers where it does not exist.</summary>
    public static Task WriteNotFoundAsync(HttpContext context)
    {
        var problemDetails = context.RequestServices.GetRequiredService<IProblemDetailsCreator>().EndpointNotFound();

        return Results.Problem(problemDetails).ExecuteAsync(context);
    }

    /// <summary>
    /// Whether <paramref name="endpoint"/> was found missing from this environment. A request wrapper skips such an
    /// endpoint, so its 404 answers before any check, whichever final convention runs last.
    /// </summary>
    public static bool IsUnavailable(EndpointBuilder endpoint) =>
        endpoint.Metadata.Contains(UnavailableMarker.Instance);

    /// <summary>Makes <paramref name="endpoint"/> answer 404 to every request, replacing any wrapper added before.</summary>
    public static void MarkUnavailable(EndpointBuilder endpoint)
    {
        if (!IsUnavailable(endpoint))
        {
            endpoint.Metadata.Add(UnavailableMarker.Instance);
        }

        endpoint.RequestDelegate = WriteNotFoundAsync;
    }

    private sealed class UnavailableMarker
    {
        public static readonly UnavailableMarker Instance = new();
    }
}
