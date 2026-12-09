// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.Resources;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Api;

/// <summary>
/// Applies an endpoint's same-origin requirement, shared by the <c>RequireSameOrigin()</c> convention and the MVC
/// <c>[RequireSameOrigin]</c> attribute so both answer one request the same way.
/// </summary>
internal static class SameOriginGuard
{
    /// <summary>
    /// The requirement that decides for an endpoint. An attribute declared on the MVC action or its controller wins
    /// over a convention, because MVC lists a <c>MapControllers()</c> convention's metadata after the action's own
    /// attributes, where the last entry would otherwise let a blanket convention override the action. Among the
    /// attributes, or among the conventions when there is no attribute, the last one is the most specific.
    /// </summary>
    public static ISameOriginMetadata? Resolve(IReadOnlyList<object> metadata)
    {
        ISameOriginMetadata? convention = null;

        for (var index = metadata.Count - 1; index >= 0; index--)
        {
            if (metadata[index] is not ISameOriginMetadata requirement)
            {
                continue;
            }

            if (requirement is Attribute)
            {
                return requirement;
            }

            convention ??= requirement;
        }

        return convention;
    }

    /// <summary>The 403 <c>g:cross_origin_request_refused</c> problem a refused request answers with.</summary>
    public static ProblemDetails CreateRefusal(HttpContext context)
    {
        var refused = GeneralMessageDescriber.CrossOriginRequestRefused();

        return context
            .RequestServices.GetRequiredService<IProblemDetailsCreator>()
            .Forbidden(refused.Description, refused);
    }

    /// <summary>Writes the refusal as the response.</summary>
    public static Task WriteRefusalAsync(HttpContext context)
    {
        return TenantCatalogRejectionWriter.WriteAsync(context, StatusCodes.Status403Forbidden, CreateRefusal(context));
    }
}
