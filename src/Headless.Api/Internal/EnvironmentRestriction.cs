// Copyright (c) Mahmoud Shaheen. All rights reserved.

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
}
